using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;
using static FlexLab.Live.FlexUI;

namespace FlexLab.Live
{
    /// AI agent inside Unity: this computer's Claude Code (the person's own subscription) works in the project folder. It takes
    /// the FlexLab rules from the project's CLAUDE.md, edits code (live in Play too) and checks the result in the game with
    /// FlexLab commands. Claude Code's output goes to a file that the window keeps reading, so a run survives leaving Play and
    /// script reloads. There are many chats (say, one per mechanic); each has its own Claude Code conversation (--resume) and
    /// lives in Library/FlexLabLive/agent/chats.
    [InitializeOnLoad]
    public static class LiveAgent
    {
        public enum Kind { Me, Ai, Step, Error, Done, Plan }
        [Serializable] public class Line { public Kind kind; public string text; public string at; public List<string> files = new(); public bool queued; }
        [Serializable] public class Chat
        {
            public string id, title, session; public long updated; public List<Line> lines = new(); public bool archived;
            public bool Empty => lines.Count == 0;
            public string Title => string.IsNullOrWhiteSpace(title) ? "New chat" : title;
        }

        static readonly string Dir = Path.Combine("Library", "FlexLabLive", "agent");
        static string ChatsDir => Path.Combine(Dir, "chats");
        static string CurrentFile => Path.Combine(Dir, "current.txt");
        static Dictionary<string, Chat> all; static Chat current;
        public static string Now { get; private set; }
        public static event Action Changed;

        /// Model aliases of Claude Code: each always means the newest model of its family.
        public static readonly string[] Models = { "auto", "opus", "fable", "sonnet", "haiku" };
        public static string Model { get => EditorPrefs.GetString("FlexLab.Live.AgentModel", "auto"); set => EditorPrefs.SetString("FlexLab.Live.AgentModel", value); }
        /// How long the agent thinks (Claude Code --effort).
        public static readonly string[] Efforts = { "low", "medium", "high", "xhigh", "max" };
        public static readonly string[] EffortTitles = { "Low", "Medium", "High", "Extra high", "Max" };
        public static string Effort { get => EditorPrefs.GetString("FlexLab.Live.AgentEffort", "high"); set => EditorPrefs.SetString("FlexLab.Live.AgentEffort", value); }
        /// Full access: like the person's own Claude Code — their MCP servers (Blender, Maya, audio tools…), skills, plugins, any
        /// command and program on this computer. Off: only the project, Unity and a few safe commands.
        public static bool FullAccess { get => EditorPrefs.GetBool("FlexLab.Live.AgentFull", true); set => EditorPrefs.SetBool("FlexLab.Live.AgentFull", value); }

        // Run state lives in SessionState (survives script reloads): process id, chat, output file, how much was read.
        static int Pid { get => SessionState.GetInt("FlexLab.Live.AgentPid", 0); set => SessionState.SetInt("FlexLab.Live.AgentPid", value); }
        static string RunChatId { get => SessionState.GetString("FlexLab.Live.AgentChat", ""); set => SessionState.SetString("FlexLab.Live.AgentChat", value); }
        static string OutFile { get => SessionState.GetString("FlexLab.Live.AgentOut", ""); set => SessionState.SetString("FlexLab.Live.AgentOut", value); }
        static int ReadPos { get => SessionState.GetInt("FlexLab.Live.AgentPos", 0); set => SessionState.SetInt("FlexLab.Live.AgentPos", value); }
        static float StartedAt { get => SessionState.GetFloat("FlexLab.Live.AgentT", 0); set => SessionState.SetFloat("FlexLab.Live.AgentT", value); }

        public static bool Busy => Pid != 0;
        public static bool BusyIn(Chat c) => Busy && c != null && RunChatId == c.id;
        public static Chat RunChat => Busy && All.TryGetValue(RunChatId, out var c) ? c : null;
        /// How long the current run takes: "42 s", "2:05".
        public static string Elapsed { get { var t = (int)(EditorApplication.timeSinceStartup - StartedAt); return t < 60 ? t + " s" : $"{t / 60}:{t % 60:00}"; } }

        static LiveAgent() { EditorApplication.update += Tick; EditorApplication.quitting += Stop; }

        // ── is Claude Code installed ──
        static string claude;
        public static string ClaudePath => claude ??= FindClaude() ?? "";
        public static string Problem => ClaudePath.Length == 0 ? "Claude Code is not installed on this computer." : null;
        public static void Recheck() { claude = null; Changed?.Invoke(); }
        /// Doesn't block the agent, but worth knowing: a variable is set that can make Claude Code bill the paid API instead of the subscription.
        public static string Note => EnvProblem() is string env ? $"{env} is set — Claude Code may use the paid API instead of your subscription." : null;

        static string EnvProblem()
        {
            foreach (var name in new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX" })
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))) return name;
            return null;
        }

        /// Claude Code: `claude` on PATH, ~/.local/bin, Homebrew, or the one inside the Claude app (newest).
        public static string FindClaude()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            bool windows = Application.platform == RuntimePlatform.WindowsEditor;
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var extra = windows
                ? new[] { Path.Combine(appData, "npm"), Path.Combine(home, ".local", "bin"), Path.Combine(home, ".claude", "local") }
                : new[] { "/opt/homebrew/bin", "/usr/local/bin", Path.Combine(home, ".local/bin"), Path.Combine(home, ".claude/local") };
            var names = windows ? new[] { "claude.exe", "claude.cmd" } : new[] { "claude" };
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Concat(extra))
            {
                if (string.IsNullOrEmpty(dir)) continue;
                foreach (var n in names) { var p = Path.Combine(dir, n); if (File.Exists(p)) return p; }
            }
            if (windows) return null;
            var root = Path.Combine(home, "Library/Application Support/Claude/claude-code");
            if (!Directory.Exists(root)) return null;
            return Directory.GetDirectories(root)
                .OrderByDescending(d => Version.TryParse(Path.GetFileName(d), out var v) ? v : new Version(0, 0))
                .SelectMany(d => Directory.GetDirectories(d).Select(h => Path.Combine(h, "claude.app/Contents/MacOS/claude")))
                .FirstOrDefault(File.Exists);
        }

        // ── model names and subscription limits ──
        // Both come free from Claude Code's own `/usage` command: no model turn, nothing spent. The start line of the run
        // names the real model behind the alias (opus → claude-opus-5-5), the answer lists the limits (5-hour, week).
        public class Limit { public string name; public int used; public string resets; }
        public static List<Limit> Limits { get; private set; } = new();
        static readonly object infoLock = new();
        static List<Limit> gotLimits; static Dictionary<string, string> gotIds; static int infoRunning; static double limitsAt = -999;

        static string ModelId(string alias) => EditorPrefs.GetString("FlexLab.Live.ModelId." + alias, "");
        /// "Opus 5.5" from claude-opus-5-5 (the alias's real model, once known), otherwise "Opus".
        public static string ModelTitle(string model)
        {
            if (model == "auto") return "Auto";
            var id = model.StartsWith("claude-") ? model : ModelId(model);
            var m = Regex.Match(id, @"^claude-([a-z]+)-(\d+)(?:-(\d{1,2}))?(?:-\d{8})?$");
            var family = m.Success ? m.Groups[1].Value : model;
            family = char.ToUpperInvariant(family[0]) + family.Substring(1);
            return m.Success ? family + " " + m.Groups[2].Value + (m.Groups[3].Success ? "." + m.Groups[3].Value : "") : family;
        }

        /// Older versions the aliases used to give (newest first): when Opus 5.6 comes out, Opus 5.5 stays here,
        /// in "More models". Models the subscription no longer gives are dropped after a failed run.
        public static List<string> OlderModels()
        {
            var current = new HashSet<string>(Models.Skip(1).Select(ModelId));
            return EditorPrefs.GetString("FlexLab.Live.ModelsSeen", "").Split(',').Where(x => x.Length > 0 && !current.Contains(x))
                .OrderByDescending(x => x).ToList();
        }

        /// Refresh limits (and, rarely, the model names) in the background. The window calls it.
        public static void RefreshInfo(bool force = false)
        {
            if (Problem != null || infoRunning != 0) return;
            var now = EditorApplication.timeSinceStartup;
            if (!force && now - limitsAt < 300) return;
            bool models0 = limitsAt < 0 && !SessionState.GetBool("FlexLab.Live.ModelsChecked", false);   // once per Unity start
            SessionState.SetBool("FlexLab.Live.ModelsChecked", true);
            limitsAt = now;
            long.TryParse(EditorPrefs.GetString("FlexLab.Live.ModelIdsAt", "0"), out var at);
            bool models = force || models0 || DateTime.UtcNow.Ticks - at > TimeSpan.FromHours(3).Ticks || Models.Skip(1).Any(a => ModelId(a).Length == 0);
            var aliases = models ? Models.Skip(1).ToArray() : new[] { "haiku" };
            var exe = ClaudePath; var cwd = Path.GetFullPath("."); bool windows = Application.platform == RuntimePlatform.WindowsEditor;
            infoRunning = 1;
            new Thread(() =>
            {
                var ids = new Dictionary<string, string>(); List<Limit> limits = null;
                foreach (var alias in aliases)
                {
                    var (id, l) = Usage(exe, cwd, alias, windows);
                    if (id != null) ids[alias] = id;
                    if (l != null) limits ??= l;
                }
                lock (infoLock) { gotIds = models ? ids : null; gotLimits = limits; }
                infoRunning = 2;
            }) { IsBackground = true }.Start();
        }

        static (string id, List<Limit> limits) Usage(string exe, string cwd, string alias, bool windows)
        {
            try
            {
                var args = $"--print --output-format stream-json --verbose --model {alias} --max-turns 1 --strict-mcp-config --mcp-config \"{{\\\"mcpServers\\\":{{}}}}\"";
                var psi = windows && exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                    ? new ProcessStartInfo("cmd.exe", "/c \"\"" + exe + "\" " + args + "\"") : new ProcessStartInfo(exe, args);
                psi.WorkingDirectory = cwd; psi.UseShellExecute = false; psi.CreateNoWindow = true;
                psi.RedirectStandardInput = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.EnvironmentVariables["DISABLE_AUTOUPDATER"] = "1";
                if (!windows) psi.EnvironmentVariables["PATH"] = ShellPath();
                using var p = Process.Start(psi);
                p.StandardInput.WriteLine("/usage"); p.StandardInput.Close();
                p.ErrorDataReceived += (_, _) => { }; p.BeginErrorReadLine();
                var read = p.StandardOutput.ReadToEndAsync();
                if (!read.Wait(60000)) { try { p.Kill(); } catch { } return (null, null); }   // a hung claude must not block the limits forever
                var outText = read.Result;
                p.WaitForExit(5000);
                string id = null, result = null;
                foreach (var line in outText.Split('\n'))
                {
                    if (!line.StartsWith("{")) continue;
                    JObject ev; try { ev = JObject.Parse(line); } catch { continue; }
                    if ((string)ev["type"] == "system" && (string)ev["subtype"] == "init") id = (string)ev["model"];
                    if ((string)ev["type"] == "result") result = (string)ev["result"];
                }
                var limits = new List<Limit>();
                foreach (var line in (result ?? "").Split('\n'))
                {
                    var m = Regex.Match(line, @"^\s*Current ([^:]+):\s*(\d+(?:\.\d+)?)% used(?:\s*·\s*resets (.+))?\s*$");
                    if (!m.Success) continue;
                    var what = m.Groups[1].Value.Trim();
                    var name = Regex.IsMatch(what, "session", RegexOptions.IgnoreCase) ? "5-hour"
                        : Regex.Replace(Regex.Replace(what, @"\s*\(all models\)", "", RegexOptions.IgnoreCase), @"^week\s*\((.+)\)$", "$1 week", RegexOptions.IgnoreCase);
                    if (name.Equals("week", StringComparison.OrdinalIgnoreCase)) name = "Week";
                    limits.Add(new Limit { name = name, used = (int)Math.Round(double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)), resets = m.Groups[3].Success ? m.Groups[3].Value.Trim() : null });
                }
                return (id != null && id.StartsWith("claude-") ? id : null, result != null ? limits : null);
            }
            catch { return (null, null); }
        }

        /// One quick question to Claude Code, no tools (e.g. "group these changes"): the answer text, or null. Any thread.
        public static string Quick(string exe, string cwd, string prompt, bool windows, string model = "sonnet", int timeoutMs = 90000)
        {
            try
            {
                var args = $"--print --output-format json --model {model} --effort low --max-turns 1 --strict-mcp-config --mcp-config \"{{\\\"mcpServers\\\":{{}}}}\"";
                var psi = windows && exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                    ? new ProcessStartInfo("cmd.exe", "/c \"\"" + exe + "\" " + args + "\"") : new ProcessStartInfo(exe, args);
                psi.WorkingDirectory = cwd; psi.UseShellExecute = false; psi.CreateNoWindow = true;
                psi.RedirectStandardInput = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.EnvironmentVariables["DISABLE_AUTOUPDATER"] = "1";
                if (!windows) psi.EnvironmentVariables["PATH"] = ShellPath();
                using var p = Process.Start(psi);
                var w = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)); w.Write(prompt); w.Close();
                p.ErrorDataReceived += (_, _) => { }; p.BeginErrorReadLine();
                var read = p.StandardOutput.ReadToEndAsync();
                if (!read.Wait(timeoutMs)) { try { p.Kill(); } catch { } return null; }
                p.WaitForExit(5000);
                var j = JObject.Parse(read.Result.Trim());
                return (bool?)j["is_error"] == true ? null : (string)j["result"];
            }
            catch { return null; }
        }

        /// PATH for Claude Code (an npm install needs node; Unity started from the Hub/Finder has a short PATH).
        static string ShellPath()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return (Environment.GetEnvironmentVariable("PATH") ?? "") + ":/usr/bin:/bin:/usr/local/bin:/opt/homebrew/bin:" + Path.Combine(home, ".local/bin") + ":" + Path.Combine(home, ".unity/bin");
        }

        static void ApplyInfo()
        {
            if (infoRunning != 2) return;
            lock (infoLock)
            {
                if (gotLimits != null) Limits = gotLimits;
                if (gotIds != null && gotIds.Count > 0)
                {
                    var seen = new HashSet<string>(EditorPrefs.GetString("FlexLab.Live.ModelsSeen", "").Split(',').Where(x => x.Length > 0));
                    foreach (var kv in gotIds) { EditorPrefs.SetString("FlexLab.Live.ModelId." + kv.Key, kv.Value); seen.Add(kv.Value); }
                    EditorPrefs.SetString("FlexLab.Live.ModelsSeen", string.Join(",", seen));
                    EditorPrefs.SetString("FlexLab.Live.ModelIdsAt", DateTime.UtcNow.Ticks.ToString());
                }
                gotLimits = null; gotIds = null;
            }
            infoRunning = 0;
            Changed?.Invoke();
        }

        // ── chats ──
        static Dictionary<string, Chat> All { get { if (all == null) LoadAll(); return all; } }
        /// Chats for the list on the left, newest first; an empty chat shows only while it is the open one.
        public static List<Chat> Chats => All.Values.Where(c => !c.archived && (!c.Empty || c == current)).OrderByDescending(c => c.updated).ToList();
        public static List<Chat> Archived => All.Values.Where(c => c.archived).OrderByDescending(c => c.updated).ToList();

        /// Archive: out of the list, kept on disk (the "Archived" list at the bottom); unarchive brings it back.
        public static void Archive(Chat c, bool on)
        {
            if (c == null || (on && BusyIn(c))) return;
            c.archived = on; Save(c);
            if (on && current == c) { current = null; Open(Chats.FirstOrDefault() ?? Create()); }
            Changed?.Invoke();
        }
        public static Chat Current
        {
            get
            {
                if (current != null) return current;
                string id = null; try { if (File.Exists(CurrentFile)) id = File.ReadAllText(CurrentFile).Trim(); } catch { }
                // a new empty chat is not on disk — after a script reload (entering Play) it is still that new chat
                current = !string.IsNullOrEmpty(id) ? (All.TryGetValue(id, out var c) ? c : Create(id)) : All.Values.OrderByDescending(x => x.updated).FirstOrDefault() ?? Create();
                return current;
            }
        }
        public static List<Line> Lines => Current.lines;

        public static void Open(Chat c)
        {
            if (c == null || c == current) return;
            if (current != null && current.Empty && current != c) all?.Remove(current.id);   // don't keep empty chats
            current = c;
            if (c.archived) { c.archived = false; Save(c); }   // opening an archived chat brings it back
            try { Directory.CreateDirectory(Dir); File.WriteAllText(CurrentFile, c.id); } catch { }
            Changed?.Invoke();
        }
        /// New chat (the "+" button). If the open chat is still empty, it already is the new one.
        public static Chat NewChat() { if (Current.Empty) return Current; var c = Create(); Open(c); return c; }
        public static void NewConversation() => NewChat();

        public static void Rename(Chat c, string title) { if (c == null || string.IsNullOrWhiteSpace(title)) return; c.title = title.Trim(); Save(c); Changed?.Invoke(); }
        public static void Delete(Chat c)
        {
            if (c == null || BusyIn(c)) return;
            try { var f = FileOf(c); if (File.Exists(f)) File.Delete(f); } catch { }
            All.Remove(c.id);
            if (current == c) { current = null; Open(All.Values.OrderByDescending(x => x.updated).FirstOrDefault() ?? Create()); }
            Changed?.Invoke();
        }

        static Chat Create(string id = null) { var c = new Chat { id = id ?? DateTime.Now.ToString("yyyyMMdd-HHmmss-") + Guid.NewGuid().ToString("N").Substring(0, 6), updated = DateTime.Now.Ticks }; All[c.id] = c; return c; }
        static string FileOf(Chat c) => Path.Combine(ChatsDir, c.id + ".json");
        static void Save(Chat c) { if (c == null || c.Empty) return; try { Directory.CreateDirectory(ChatsDir); File.WriteAllText(FileOf(c), JsonUtility.ToJson(c)); } catch { } }

        static void LoadAll()
        {
            all = new Dictionary<string, Chat>();
            // The old single chat (chat.json) becomes the first chat in the list.
            var old = Path.Combine(Dir, "chat.json");
            if (File.Exists(old))
                try
                {
                    var o = JsonUtility.FromJson<Chat>(File.ReadAllText(old));
                    if (o != null && !o.Empty) { var t = File.GetLastWriteTime(old); o.id = t.ToString("yyyyMMdd-HHmmss-fff"); o.updated = t.Ticks; o.title = AutoTitle(o); Save(o); }
                    File.Move(old, old + ".old");
                }
                catch { }
            if (!Directory.Exists(ChatsDir)) return;
            foreach (var f in Directory.GetFiles(ChatsDir, "*.json"))
                try { var c = JsonUtility.FromJson<Chat>(File.ReadAllText(f)); if (c != null && !string.IsNullOrEmpty(c.id)) all[c.id] = c; } catch { }
        }

        static string AutoTitle(Chat c)
        {
            var first = c.lines.FirstOrDefault(l => l.kind == Kind.Me)?.text ?? "";
            first = first.Split('\n')[0].Trim();
            return first.Length > 48 ? first.Substring(0, 46).TrimEnd() + "…" : first;
        }

        static void Add(Chat c, Kind k, string text, List<string> files = null, bool queued = false)
        {
            if (c == null || (string.IsNullOrWhiteSpace(text) && (files == null || files.Count == 0))) return;
            c.lines.Add(new Line { kind = k, text = (text ?? "").Trim(), at = DateTime.Now.ToString("HH:mm"), files = files?.ToList() ?? new List<string>(), queued = queued });
            if (k == Kind.Error && !text.StartsWith("Stopped.")) FlexReport.Agent(text);   // FlexLab AI failures go to the FlexLab team too (not the person's own Stop)
            if (c.lines.Count > 600) c.lines.RemoveRange(0, c.lines.Count - 600);
            if (string.IsNullOrWhiteSpace(c.title) && k == Kind.Me) c.title = AutoTitle(c);
            c.updated = DateTime.Now.Ticks;
            if (!All.ContainsKey(c.id)) All[c.id] = c;
            Save(c); Changed?.Invoke();
        }

        /// Ask the agent in the open chat. It works in the project folder; the rules come from the project's CLAUDE.md (FlexLab section).
        /// While the agent works in this chat, the message waits and goes right after (like a clarification).
        public static void Ask(string text, List<string> files = null)
        {
            files ??= new List<string>();
            if (string.IsNullOrWhiteSpace(text) && files.Count == 0) return;
            var chat = Current;
            if (Problem != null) { Add(chat, Kind.Error, Problem); return; }
            if (Busy) { if (BusyIn(chat)) Add(chat, Kind.Me, text, files, queued: true); return; }
            Add(chat, Kind.Me, text, files);
            Start(chat, text, files);
            var task = text.Trim().Split('\n')[0];
            RoomHistory.Mine("asked FlexLab AI: " + (task.Length > 70 ? task.Substring(0, 70) + "…" : task), "ai:" + chat.id);
        }

        // ── scene objects in a message ──
        // A selected object travels as "obj:<scene>|<path in hierarchy>|<components>|<position>" — the agent gets it as text.
        public static bool IsObjectRef(string s) => s != null && s.StartsWith("obj:");
        public static string ObjectRef(GameObject g) => ObjectRef(g, null);
        /// A component also carries its field values (what the person sees in the Inspector).
        public static string ObjectRef(GameObject g, Component only)
        {
            string Clean(string x) => (x ?? "").Replace("|", "/").Replace("\n", " ");
            var path = global::Hot.PathOf(g);   // with [n] for same-named neighbours — Hot.Find understands it
            var comps = string.Join(", ", g.GetComponents<Component>().Where(c => c != null && c is not Transform).Select(c => c.GetType().Name));
            var p = g.transform.position;
            var r = $"obj:{Clean(g.scene.path)}|{Clean(path)}@@{g.GetInstanceID()}|{Clean(comps)}|" + string.Format(CultureInfo.InvariantCulture, "{0:0.##}, {1:0.##}, {2:0.##}", p.x, p.y, p.z);
            if (only == null) return r;
            var fields = new List<string>();
            try
            {
                var so = new SerializedObject(only); var it = so.GetIterator();
                for (bool enter = true; it.NextVisible(enter) && fields.Count < 20; enter = false)
                {
                    if (it.name == "m_Script") continue;
                    string v = it.propertyType switch
                    {
                        SerializedPropertyType.Integer => it.intValue.ToString(), SerializedPropertyType.Boolean => it.boolValue.ToString(),
                        SerializedPropertyType.Float => it.floatValue.ToString("0.###", CultureInfo.InvariantCulture), SerializedPropertyType.String => "\"" + it.stringValue + "\"",
                        SerializedPropertyType.Enum => it.enumDisplayNames.ElementAtOrDefault(it.enumValueIndex) ?? it.enumValueIndex.ToString(),
                        SerializedPropertyType.ObjectReference => it.objectReferenceValue ? it.objectReferenceValue.name : "none",
                        SerializedPropertyType.Vector2 => string.Format(CultureInfo.InvariantCulture, "({0:0.###}, {1:0.###})", it.vector2Value.x, it.vector2Value.y),
                        SerializedPropertyType.Vector3 => string.Format(CultureInfo.InvariantCulture, "({0:0.###}, {1:0.###}, {2:0.###})", it.vector3Value.x, it.vector3Value.y, it.vector3Value.z),
                        SerializedPropertyType.Color => string.Format(CultureInfo.InvariantCulture, "rgba({0:0.##}, {1:0.##}, {2:0.##}, {3:0.##})", it.colorValue.r, it.colorValue.g, it.colorValue.b, it.colorValue.a), _ => null
                    };
                    if (v != null) fields.Add(it.name + " = " + v);
                }
            }
            catch { }
            return r + $"|{Clean(only.GetType().Name)}|{Clean(string.Join("; ", fields))}";
        }
        public static string AttachName(string a)
        {
            if (!IsObjectRef(a)) return Path.GetFileName(a.TrimEnd('/', '\\'));
            var f = a.Substring(4).Split('|'); var pth = f[1].Split(new[] { "@@" }, StringSplitOptions.None)[0]; var name = pth.Substring(pth.LastIndexOf('/') + 1);
            return f.Length > 4 ? $"{f[4]} ({name})" : name;
        }
        /// One line about an attachment — for the tooltip and for the agent.
        public static string AttachInfo(string a)
        {
            if (!IsObjectRef(a)) return a + (Directory.Exists(a) ? "  (folder)" : "");
            var f = a.Substring(4).Split('|');
            var pi = f[1].Split(new[] { "@@" }, StringSplitOptions.None); var path = pi[0]; var id = pi.Length > 1 ? pi[1] : null;
            var find = id != null ? $" — get it: Hot.Obj({id}) (Edit mode) or Hot.Find(\"{path}\") (in Play)" : $" — get it: Hot.Find(\"{path}\")";
            var where = $"scene object “{path}” in {(f[0].Length > 0 ? f[0] : "the open scene")}{find}";
            if (f.Length > 4) return $"component {f[4]} on {where}" + (f.Length > 5 && f[5].Length > 0 ? $"; its fields: {f[5]}" : "");
            return where + (f.Length > 2 && f[2].Length > 0 ? $" (components: {f[2]})" : "") + (f.Length > 3 ? $" at ({f[3]})" : "");
        }

        // ── skills: the same ones as in the person's Claude Code (terminal, desktop app) — ~/.claude, plugins, the project ──
        static string SkillsFile => Path.Combine(Dir, "skills.txt");
        static List<string> skills;
        /// Skill names Claude Code reported on its last run (for "/" in the chat).
        public static List<string> Skills
        {
            get
            {
                if (skills != null) return skills;
                try { skills = File.Exists(SkillsFile) ? File.ReadAllLines(SkillsFile).Where(x => x.Length > 0).ToList() : new List<string>(); }
                catch { skills = new List<string>(); }
                return skills;
            }
        }

        /// Files the person attached: pasted pictures and screenshots are kept here (inside the project, the agent can read them).
        public static string AttachDir => Path.Combine(Dir, "attachments");

        static void Start(Chat chat, string text, List<string> files)
        {
            Directory.CreateDirectory(Dir);
            var root = Path.GetFullPath(".");
            var prompt = Path.GetFullPath(Path.Combine(Dir, "prompt.txt"));
            var outp = Path.GetFullPath(Path.Combine(Dir, $"run-{DateTime.Now:HHmmss}.jsonl"));
            File.WriteAllText(prompt, Prompt(text, files), new UTF8Encoding(false));
            var model = Model == "auto" ? (text.Length < 80 ? "sonnet" : "opus") : Model;   // short asks go to the fast model
            var args = new List<string> { "--print", "--output-format", "stream-json", "--verbose", "--model", model, "--max-turns", "120" };
            if (FullAccess)
                // like the person's own Claude Code: their MCP servers, skills and plugins load as usual; every command and program is allowed
                args.AddRange(new[] { "--permission-mode", "bypassPermissions" });
            else
                args.AddRange(new[] { "--permission-mode", "acceptEdits",
                    "--strict-mcp-config", "--mcp-config", "{\"mcpServers\":{}}",
                    "--allowedTools", "Read,Edit,Write,MultiEdit,Glob,Grep,TodoWrite,WebSearch,WebFetch,Skill,Bash(unity:*),Bash(sleep:*),Bash(ls:*),Bash(touch:*),Bash(grep:*),Bash(mkdir:*),Bash(git status:*),Bash(git diff:*),Bash(git log:*)" });
            // scene/asset files are never edited as text (Unity has them open) — blocked, not only asked; scene files aren't read either
            args.Add("--disallowedTools"); args.Add(string.Join(",", new[] { "unity", "prefab", "mat", "asset", "controller", "anim" }.SelectMany(x => new[] { $"Edit(**/*.{x})", $"Write(**/*.{x})", $"MultiEdit(**/*.{x})" }).Concat(new[] { "Read(**/*.unity)", "Bash(git push:*)", "Bash(gh pr create:*)", "Bash(gh repo sync:*)" })));
            // the FlexLab rules go with every run — they work even if nobody copied them into CLAUDE.md
            if (RulesFile() is string rules) { args.Add("--append-system-prompt-file"); args.Add(rules); }
            if (Array.IndexOf(Efforts, Effort) >= 0) { args.Add("--effort"); args.Add(Effort); }
            // commits are the person's: no "Co-Authored-By: Claude" or "Generated with Claude" lines
            args.Add("--settings"); args.Add("{\"includeCoAuthoredBy\":false,\"attribution\":{\"commit\":\"\",\"pr\":\"\"}}");
            if (!string.IsNullOrEmpty(chat.session)) { args.Add("--resume"); args.Add(chat.session); }
            // attached files and folders outside the project: let the agent read them
            foreach (var dir in files.Where(f => !IsObjectRef(f)).Select(f => Directory.Exists(f) ? f : Path.GetDirectoryName(f)).Where(d => !string.IsNullOrEmpty(d)).Distinct())
                if (!Path.GetFullPath(dir).StartsWith(root + Path.DirectorySeparatorChar)) { args.Add("--add-dir"); args.Add(dir); }
            bool windows = Application.platform == RuntimePlatform.WindowsEditor;
            // Windows: backslashes before a closing quote are doubled (D:\ would otherwise eat the quote)
            string Q(string a) => windows ? "\"" + Regex.Replace(a.Replace("\"", "\\\""), @"(\\+)$", "$1$1") + "\"" : "'" + a.Replace("'", "'\\''") + "'";
            var cmd = Q(ClaudePath) + " " + string.Join(" ", args.Select(Q)) + " < " + Q(prompt) + " > " + Q(outp) + " 2>&1";
            var psi = windows ? new ProcessStartInfo("cmd.exe", "/c \"" + cmd + "\"") : new ProcessStartInfo("/bin/sh", "-c " + Q(cmd));
            psi.WorkingDirectory = root; psi.UseShellExecute = false; psi.CreateNoWindow = true;
            if (!windows)
            {
                psi.EnvironmentVariables["PATH"] = ShellPath();
            }
            psi.EnvironmentVariables["DISABLE_AUTOUPDATER"] = "1";
            psi.EnvironmentVariables["MCP_TIMEOUT"] = "15000";   // an MCP server that doesn't answer must not hold the run
            // FlexLab never pushes (the owner's rule): even a push hidden in a script goes to an address that doesn't exist
            var pushTo = new[] { "https://", "http://", "git@", "ssh://", "git://", "file://", "/" };
            psi.EnvironmentVariables["GIT_CONFIG_COUNT"] = pushTo.Length.ToString();
            for (int i = 0; i < pushTo.Length; i++)
            {
                psi.EnvironmentVariables["GIT_CONFIG_KEY_" + i] = "url.flexlab-never-pushes:.pushInsteadOf";
                psi.EnvironmentVariables["GIT_CONFIG_VALUE_" + i] = pushTo[i];
            }
            try
            {
                var p = Process.Start(psi);
                runProc = p; Pid = p.Id; RunChatId = chat.id; OutFile = outp; ReadPos = 0; StartedAt = (float)EditorApplication.timeSinceStartup;
                CleanOldRuns();
                Now = "thinking"; Changed?.Invoke();
            }
            catch (Exception e) { Add(chat, Kind.Error, "Couldn't start Claude Code: " + e.Message); }
        }

        static string Prompt(string text, List<string> files)
        {
            var scene = UnityEditor.SceneManagement.EditorSceneManager.GetActiveScene();
            return
            "You are FlexLab AI, an AI agent working right from the open Unity editor of this game project. Be quick and direct: " +
            "a simple ask is one or two commands — don't explore the project, don't read files you don't need.\n" +
            $"Unity right now: {(EditorApplication.isPlaying ? "IN PLAY (the game is running)" : "Edit mode (not in Play)")}, open scene " +
            $"{(scene.path.Length > 0 ? scene.path : "(untitled)")}{(scene.isDirty ? " — it has unsaved edits of the person" : "")}.\n" +
            "Objects in the scene, prefabs, materials, component values: ONE call `unity command flexlab run --project-path . --code '<C#>'` " +
            "(code with ' or many lines: write it to Library/FlexLabLive/agent-run.txt and pass --file instead). Inside: get the object " +
            "(Hot.Obj(id), if null Hot.Find(\"Path/In/Hierarchy\")), Undo.RecordObject(...) before each change, for a material use r.sharedMaterial " +
            "(a new one: new Material(old) + AssetDatabase.CreateAsset(m, AssetDatabase.GenerateUniqueAssetPath(\"<folder of the old one>/Name.mat\"))), then " +
            (EditorApplication.isPlaying ? "Hot.Keep(go) so it stays after Play, " : "save the scene only if it had no unsaved edits before: if (!wasDirty) EditorSceneManager.SaveScene(go.scene); ") +
            "and `return` the new values to check.\n" +
            "Work like a normal Claude Code: small details — pick the obvious option yourself and say it (rotate = around world Y, \"a bit\" = 0.5 m). " +
            "If something that changes the result is unclear (which object, how a mechanic should behave, a risky or irreversible step), " +
            "ask BEFORE doing it: end your answer with exactly\nQUESTION: <one short question>\n1. <option> (recommended)\n2. <option>\n(2–4 options) — " +
            "the person picks a button or writes their own answer, and you continue. For bigger work keep a plan with TodoWrite.\n" +
            "Code (mechanics): edit .cs files — the FlexLab rules (code in Play without a recompile, checks in the game) are in your instructions.\n" +
            (FullAccess ? "You have this whole computer like a normal Claude Code: other programs (Blender, Maya, audio tools, ffmpeg…) through their " +
                "command line (e.g. Blender in the background: `/Applications/Blender.app/Contents/MacOS/Blender -b --python file.py`, export .fbx/.glb " +
                "into Assets/…, then AssetDatabase.ImportAsset + place it with flexlab run) or through your MCP servers; use subagents for big parallel work.\n" : "") +
            "Save to git when asked (\"commit\", \"save\"): `unity command flexlab commit --project-path . --message '<short message>'` — a local commit, works in Play; " +
            "in a FlexLab room only the host can. NEVER git push. No Co-Authored-By / Claude / AI lines in commit messages.\n" +
            "Finish with 1–3 short sentences on what you did, in the language of the request.\n\n" +
            "Request: " + (string.IsNullOrWhiteSpace(text) ? "look at the attached files." : SkillAsk(text)) +
            (files.Count == 0 ? "" : "\n\nAttached (files: look with Read; pictures are screenshots or references; scene objects are what the person selected in Unity):\n" +
                string.Join("\n", files.Select(f => "- " + AttachInfo(f))));
        }

        /// "/name rest" typed in the chat — use that skill (or slash command) of the person's Claude Code for the rest.
        static string SkillAsk(string text)
        {
            var m = Regex.Match(text.Trim(), @"^/([\w:.-]+)\s*(.*)$", RegexOptions.Singleline);
            return m.Success ? $"use the skill /{m.Groups[1].Value} (the Skill tool) for this: {(m.Groups[2].Value.Length > 0 ? m.Groups[2].Value : "follow it")}" : text;
        }

        /// AGENT.md of this package — the rules for agents, passed with every run.
        static string RulesFile()
        {
            try
            {
                var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(LiveAgent).Assembly);
                var f = pkg != null ? Path.Combine(pkg.resolvedPath, "AGENT.md") : null;
                return f != null && File.Exists(f) ? f : null;
            }
            catch { return null; }
        }

        /// Keep the last 20 run logs (each can be MBs; the disk is small).
        static void CleanOldRuns()
        {
            try { foreach (var f in new DirectoryInfo(Dir).GetFiles("run-*.jsonl").OrderByDescending(f => f.LastWriteTime).Skip(20)) f.Delete(); } catch { }
        }

        public static void Stop()
        {
            if (!Busy) return;
            // Stop Claude Code itself too (it is a child of the shell).
            try
            {
                var psi = Application.platform == RuntimePlatform.WindowsEditor
                    ? new ProcessStartInfo("taskkill", $"/T /F /PID {Pid}") : new ProcessStartInfo("/usr/bin/pkill", $"-TERM -P {Pid}");
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                Process.Start(psi)?.WaitForExit(3000);
            }
            catch { }
            try { Process.GetProcessById(Pid).Kill(); } catch { }
            Finish("stopped");
        }

        /// Text of queued messages that never went out (the run was stopped) — the window puts it back into the input.
        public static string Unsent;

        static void Finish(string error)
        {
            ReadNew();
            var chat = RunChat;
            Pid = 0; Now = null;
            if (error != null) Add(chat, Kind.Error, error == "stopped" ? "Stopped. What was done before stays (Ctrl+Z or Restore from autosave in FlexLab)." : "Failed: " + error);
            else if (!gotResult) Add(chat, Kind.Error, "Claude Code returned nothing. " + Short(lastRaw));
            gotResult = false; lastRaw = null; RunChatId = "";
            limitsAt = -999;   // a run used some of the limit — show the new numbers
            var queued = chat?.lines.Where(l => l.queued).ToList() ?? new List<Line>();
            foreach (var l in queued) l.queued = false;
            if (chat != null && queued.Count > 0 && error == "stopped")
            {
                foreach (var l in queued) chat.lines.Remove(l);
                Unsent = string.Join("\n\n", queued.Select(l => l.text).Where(t => t.Length > 0));
                queued.Clear();
            }
            runProc = null;
            if (chat != null && queued.Count > 0 && error != "stopped")
            {   // messages written while it worked go next, in the same conversation
                Save(chat);
                Start(chat, string.Join("\n\n", queued.Select(l => l.text).Where(t => t.Length > 0)), queued.SelectMany(l => l.files).Distinct().ToList());
                return;
            }
            if (chat != null) Save(chat);
            if (!UnityEditorInternal.InternalEditorUtility.isApplicationActive) EditorApplication.Beep();   // done while you were elsewhere
            Changed?.Invoke();
        }

        static bool gotResult; static string lastRaw; static Process runProc; static double nextTick;
        static void Tick()
        {
            ApplyInfo();
            if (!Busy) return;
            var now = EditorApplication.timeSinceStartup;
            if (now < nextTick) return;
            nextTick = now + 0.2;   // 5 times a second is plenty — the game keeps its frames
            ReadNew();
            bool alive;
            try { runProc ??= Process.GetProcessById(Pid); alive = !runProc.HasExited; } catch { alive = false; }
            if (!alive) { Finish(null); return; }
            if (now - StartedAt > 1800) Stop();
        }

        static void ReadNew()
        {
            var f = OutFile;
            if (string.IsNullOrEmpty(f) || !File.Exists(f)) return;
            byte[] bytes;
            try
            {
                using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length <= ReadPos) return;
                fs.Seek(ReadPos, SeekOrigin.Begin);   // only what was added since last time (ReadPos counts bytes)
                bytes = new byte[fs.Length - ReadPos]; int n = 0;
                while (n < bytes.Length) { int r = fs.Read(bytes, n, bytes.Length - n); if (r <= 0) break; n += r; }
                if (n < bytes.Length) Array.Resize(ref bytes, n);
            }
            catch { return; }
            var end = Array.LastIndexOf(bytes, (byte)'\n');
            if (end < 0) return;
            ReadPos += end + 1;
            foreach (var line in Encoding.UTF8.GetString(bytes, 0, end).Split('\n')) OnLine(line.Trim());
        }

        static void OnLine(string line)
        {
            if (line.Length == 0) return;
            if (!line.StartsWith("{")) { lastRaw = line; return; }
            JObject ev; try { ev = JObject.Parse(line); } catch { return; }
            var chat = RunChat;
            if ((string)ev["session_id"] is string sid && sid.Length > 0 && chat != null) chat.session = sid;
            if ((string)ev["type"] == "system" && (string)ev["subtype"] == "init" && ev["skills"] is JArray sk)
                try { File.WriteAllLines(SkillsFile, sk.Select(x => x.Type == JTokenType.String ? (string)x : (string)x["name"]).Where(x => !string.IsNullOrEmpty(x))); skills = null; } catch { }
            switch ((string)ev["type"])
            {
                case "assistant":
                    foreach (var b in ev["message"]?["content"] as JArray ?? new JArray())
                    {
                        if ((string)b["type"] == "tool_use" && (string)b["name"] == "TodoWrite" && b["input"]?["todos"] is JArray todos && chat != null)
                        {   // the plan, like in Claude Code: one checklist per run, updated in place
                            var planText = string.Join("\n", todos.Select(t => (string)t["status"] + "|" + ((string)t["status"] == "in_progress" ? (string)t["activeForm"] ?? (string)t["content"] : (string)t["content"])));
                            var lastMe = chat.lines.FindLastIndex(x => x.kind == Kind.Me && !x.queued);
                            var plan = chat.lines.FindLastIndex(x => x.kind == Kind.Plan);
                            if (plan > lastMe) { chat.lines[plan].text = planText; Save(chat); Changed?.Invoke(); } else Add(chat, Kind.Plan, planText);
                            Now = todos.FirstOrDefault(t => (string)t["status"] == "in_progress")?["activeForm"]?.ToString() ?? "plans";
                        }
                        else if ((string)b["type"] == "tool_use") { var s = Describe((string)b["name"], b["input"] as JObject); Add(chat, Kind.Step, s); Now = s; }
                        else if ((string)b["type"] == "text" && ((string)b["text"])?.Trim().Length > 0) Now = "writing the answer";
                    }
                    Changed?.Invoke();
                    break;
                case "result":
                    gotResult = true;
                    var text = (string)ev["result"];
                    if ((bool?)ev["is_error"] == true)
                    {
                        if ((text ?? "").IndexOf("conversation", StringComparison.OrdinalIgnoreCase) >= 0 && chat != null) chat.session = null;
                        if (Model.StartsWith("claude-") && Regex.IsMatch(text ?? "", "model", RegexOptions.IgnoreCase))
                        {   // an old model the subscription no longer gives — out of the menu, back to Auto
                            EditorPrefs.SetString("FlexLab.Live.ModelsSeen", string.Join(",", EditorPrefs.GetString("FlexLab.Live.ModelsSeen", "").Split(',').Where(x => x != Model)));
                            Model = "auto";
                        }
                        Add(chat, Kind.Error, "Claude Code returned an error: " + Short(text ?? (string)ev["subtype"]));
                    }
                    else Add(chat, Kind.Ai, string.IsNullOrWhiteSpace(text) ? "Done." : Plain(text));
                    var secs = EditorApplication.timeSinceStartup - StartedAt;
                    if (secs > 0) Add(chat, Kind.Done, secs < 60 ? $"{secs:0} s" : $"{(int)secs / 60} min {(int)secs % 60} s");
                    break;
            }
        }

        /// An agent step in plain words.
        public static string Describe(string tool, JObject input)
        {
            string F(string key) => Path.GetFileName((string)input?[key] ?? "");
            var cmd = (string)input?["command"] ?? "";
            switch (tool)
            {
                case "Read": return "reads " + F("file_path");
                case "Edit": case "MultiEdit": return "edits " + F("file_path");
                case "Write": return (File.Exists((string)input?["file_path"] ?? "") ? "rewrites " : "creates ") + F("file_path");
                case "Glob": case "Grep": return "searches the project";
                case "TodoWrite": return "makes a plan";
                case "Bash":
                    if (cmd.Contains("flexlab run")) return "checks in the game";
                    if (cmd.Contains("flexlab wait")) return "waits for the change to apply";
                    if (cmd.Contains("flexlab restart")) return "restarts the game";
                    if (cmd.Contains("flexlab shot")) return "looks at the game screen";
                    if (cmd.Contains("flexlab status")) return "checks how the change went";
                    if (cmd.Contains("hot-status") || cmd.Contains("run-result")) return "reads the check result";
                    if (cmd.StartsWith("sleep")) return "waits";
                    return "runs: " + Short(cmd, 50);
                default: return tool;
            }
        }

        /// The answer without markdown — Unity can't draw it: [text](link) → text, `code` → code, **bold** → bold.
        static string Plain(string s)
        {
            s = Regex.Replace(s, @"\[([^\]]+)\]\([^)]*\)", "$1");
            s = s.Replace("**", "").Replace("`", "");
            s = Regex.Replace(s, @"(?m)^#+\s*", "");
            return s;
        }

        static string Short(string s, int max = 300) => s == null ? "" : s.Length > max ? s.Substring(0, max) + "…" : s;
    }

    /// The agent window — a tab next to the Inspector (like the chat in Claude / Cursor). Chats on the left, "+" for a new one.
    /// Everything is drawn by hand.
    public class LiveAgentWindow : EditorWindow
    {
        string input = ""; Vector2 scroll, sideScroll; bool focusInput, stick = true; string sig = ""; double lastPaint;
        string renaming, renameText = ""; readonly HashSet<string> expanded = new();
        readonly List<string> attach = new(); bool dragging;
        static readonly Dictionary<string, Texture2D> thumbs = new();
        static bool SidebarOn { get => EditorPrefs.GetBool("FlexLab.Live.AgentSidebar", true); set => EditorPrefs.SetBool("FlexLab.Live.AgentSidebar", value); }
        const float Header = 40, SideW = 210, MaxW = 760;

        public static void Open()
        {
            var inspector = typeof(Editor).Assembly.GetType("UnityEditor.InspectorWindow");
            // a lost floating window (e.g. after the package was reinstalled) — close it and open a new one docked next to the Inspector
            if (inspector != null && HasOpenInstances<LiveAgentWindow>())
                foreach (var old in Resources.FindObjectsOfTypeAll<LiveAgentWindow>())
                    if (!old.docked) { try { old.Close(); } catch { DestroyImmediate(old); } }   // a window with no place on screen can't Close()
            var w = inspector != null ? GetWindow<LiveAgentWindow>("FlexLab AI", true, inspector) : GetWindow<LiveAgentWindow>("FlexLab AI", true);
            w.titleContent = new GUIContent(" FlexLab AI", TubeTab); w.minSize = new Vector2(280, 300);
            w.focusInput = true;
        }

        void OnEnable() { LiveAgent.Changed += Repaint; FlexDictation.Changed += OnDictation; Selection.selectionChanged += SelectionChanged; wantsMouseMove = true; titleContent = new GUIContent(" FlexLab AI", TubeTab); }
        void OnDisable() { LiveAgent.Changed -= Repaint; FlexDictation.Changed -= OnDictation; Selection.selectionChanged -= SelectionChanged; }

        /// Hierarchy / Scene / Project right-click → "Add to FlexLab AI": the selection goes into the message.
        [MenuItem("CONTEXT/Component/Add to FlexLab AI")]
        static void AddComponent(MenuCommand cmd)
        {
            if (cmd.context is not Component c || !c.gameObject.scene.IsValid()) return;
            Open(); GetWindow<LiveAgentWindow>().AddFiles(new[] { LiveAgent.ObjectRef(c.gameObject, c) });
        }

        [MenuItem("GameObject/Add to FlexLab AI", false, 0)]
        [MenuItem("Assets/Add to FlexLab AI", false, 20)]
        static void AddSelection()
        {
            Open();
            var w = GetWindow<LiveAgentWindow>();
            w.AddFiles(Selection.gameObjects.Where(g => g.scene.IsValid()).Select(LiveAgent.ObjectRef)
                .Concat(Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath).Where(x => x.Length > 0)));
        }
        void Update()
        {
            LiveAgent.RefreshInfo();
            if (LiveAgent.Busy && EditorApplication.timeSinceStartup - lastPaint > 0.05) Repaint();
            Blink(this);
        }

        void OnGUI()
        {
            Init();
            var e = Event.current;
            // files and folders dropped from Finder / Explorer / the Project window → attached
            var dropObjs = DragAndDrop.objectReferences.OfType<GameObject>().Where(g => g.scene.IsValid()).ToList();   // from Hierarchy
            var dropComps = DragAndDrop.objectReferences.OfType<Component>().Where(c => c && c.gameObject.scene.IsValid()).ToList();   // a component header from the Inspector
            if ((e.type == EventType.DragUpdated || e.type == EventType.DragPerform) && (DragAndDrop.paths is { Length: > 0 } || dropObjs.Count > 0 || dropComps.Count > 0) && LiveAgent.Problem == null)
            {
                DragAndDrop.visualMode = DragAndDropVisualMode.Copy; dragging = true;
                if (e.type == EventType.DragPerform) { DragAndDrop.AcceptDrag(); AddFiles(dropObjs.Select(LiveAgent.ObjectRef).Concat(dropComps.Select(c => LiveAgent.ObjectRef(c.gameObject, c))).Concat(DragAndDrop.paths)); dragging = false; focusInput = true; }
                e.Use(); Repaint();
            }
            if (e.type == EventType.DragExited) { dragging = false; Repaint(); }
            if ((e.type == EventType.ValidateCommand || e.type == EventType.ExecuteCommand) && e.commandName == "Paste"
                && !EditorGUIUtility.editingTextField && LiveAgent.Problem == null)
            {
                if (e.type == EventType.ValidateCommand) e.Use();
                else { if (!PasteThings() && !string.IsNullOrEmpty(EditorGUIUtility.systemCopyBuffer)) { input += EditorGUIUtility.systemCopyBuffer; focusInput = true; } e.Use(); }
            }
            Body();
            if (dragging && Paint)
            {
                var r = new Rect(4, 4, position.width - 8, position.height - 8);
                Box(r, new Color(accent.r, accent.g, accent.b, 0.12f), 14); Frame(r, accent, 14, 2);
                GUI.Label(r, "Drop to attach", new GUIStyle(sTitle) { fontSize = 15, alignment = TextAnchor.MiddleCenter, normal = { textColor = accent } });
            }
        }

        void AddFiles(IEnumerable<string> paths)
        {
            foreach (var p in paths)
            {
                if (LiveAgent.IsObjectRef(p)) { if (!attach.Contains(p)) attach.Add(p); continue; }
                var full = Path.GetFullPath(p);
                if ((File.Exists(full) || Directory.Exists(full)) && !attach.Contains(full)) attach.Add(full);
            }
            Repaint();
        }

        void Body()
        {
            var e = Event.current;
            if (LiveAgent.Unsent is string back && back.Length > 0) { LiveAgent.Unsent = null; input = input.Length == 0 ? back : input + "\n" + back; releaseInput = true; }
            if (e.type == EventType.MouseMove || e.type == EventType.MouseLeaveWindow) Repaint();
            if (Paint) lastPaint = EditorApplication.timeSinceStartup;
            float W = position.width, H = position.height;
            Box(new Rect(0, 0, W, H), bg, 0);

            var problem = LiveAgent.Problem;
            if (problem != null) { Setup(new Rect(0, 0, W, H), problem); return; }

            bool sideOn = SidebarOn, narrow = W < 470;
            if (sideOn && narrow) { Sidebar(new Rect(0, 0, W, H), true); return; }   // narrow window: the chat list takes the whole window
            float sw = sideOn ? SideW : 0;
            var main = new Rect(sw, 0, W - sw, H);
            Main(main, sideOn);
            if (sideOn) { Sidebar(new Rect(0, 0, sw, H), false); Box(new Rect(sw - 1, 0, 1, H), line, 0); }
        }

        // ── chat list ──
        void Sidebar(Rect r, bool full)
        {
            var e = Event.current;
            Box(r, side, 0);
            if (IconButton(new Rect(r.x + 8, 8, 26, 26), IconSidebar, "Hide chats")) SidebarOn = false;
            GUI.Label(new Rect(r.x + 40, 0, r.width - 80, Header), "Chats", sTitle);
            if (IconButton(new Rect(r.xMax - 34, 8, 26, 26), IconPlus, "New chat")) { NewChat(); if (full) SidebarOn = false; }

            var archivedCount = LiveAgent.Archived.Count;
            if (showArchived && archivedCount == 0) showArchived = false;
            var chats = showArchived ? LiveAgent.Archived : LiveAgent.Chats;
            const float rowH = 48;
            float foot = archivedCount > 0 ? 34 : 0;
            var area = new Rect(r.x, Header + 2, r.width, r.height - Header - 2 - foot);
            if (foot > 0)
            {   // "Archived (N)" / "← Chats" at the bottom
                var fr = new Rect(r.x + 6, r.yMax - foot + 2, r.width - 12, foot - 6);
                bool fh = Over(fr); if (fh) Box(fr, hover, 7);
                var fs = new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleLeft, normal = { textColor = fh ? text : muted } };
                GUI.Label(new Rect(fr.x + 10, fr.y, fr.width - 10, fr.height), showArchived ? "←  Back to chats" : $"Archived ({archivedCount})", fs);
                if (GUI.Button(fr, GUIContent.none, GUIStyle.none)) { showArchived = !showArchived; sideScroll = Vector2.zero; }
            }
            float total = chats.Count * rowH + 10, vw = area.width - (total > area.height ? 16 : 0);
            sideScroll = GUI.BeginScrollView(area, sideScroll, new Rect(0, 0, vw, total), false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            var cur = LiveAgent.Current;
            for (int i = 0; i < chats.Count; i++)
            {
                var c = chats[i];
                var row = new Rect(6, 4 + i * rowH, vw - 12, rowH - 4);
                bool hov = Over(row), selected = c == cur && !showArchived, running = LiveAgent.BusyIn(c);
                Box(row, selected ? sel : hov ? hover : Color.clear, 8);
                float right = running ? 18 : hov ? 30 : 6;
                if (hov && renaming != c.id && !running)
                {   // "…" — rename, archive, delete (like Claude Code)
                    var dots = new Rect(row.xMax - 28, row.y + 10, 22, 22);
                    bool dh = Over(dots); if (dh) Box(dots, sel, 6);
                    for (int d = -1; d <= 1; d++) Box(new Rect(dots.center.x + d * 4.5f - 1.25f, dots.center.y - 1.25f, 2.5f, 2.5f), dh ? text : muted, 1.25f);
                    if (e.type == EventType.MouseDown && e.button == 0 && dots.Contains(e.mousePosition)) { ChatMenu(c); e.Use(); }
                }
                if (renaming == c.id)
                {
                    if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)) { LiveAgent.Rename(c, renameText); renaming = null; e.Use(); }
                    else if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) { renaming = null; e.Use(); }
                    else if (e.type == EventType.MouseDown && !row.Contains(e.mousePosition)) { LiveAgent.Rename(c, renameText); renaming = null; }
                    if (renaming != null)
                    {
                        var fr = new Rect(row.x + 6, row.y + 5, row.width - 12, 20);
                        Box(fr, field, 5); Frame(fr, accent, 5);
                        GUI.SetNextControlName("chatRename");
                        renameText = EditorGUI.TextField(new Rect(fr.x + 5, fr.y + 2, fr.width - 10, 16), renameText, sSideTitle);
                        if (GUI.GetNameOfFocusedControl() != "chatRename") EditorGUI.FocusTextInControl("chatRename");
                    }
                }
                else GUI.Label(new Rect(row.x + 10, row.y + 7, row.width - 10 - right, 17), Fit(c.Title, sSideTitle, row.width - 10 - right), sSideTitle);
                GUI.Label(new Rect(row.x + 10, row.y + 25, row.width - 10 - right, 14), running ? (LiveAgent.Now ?? "working") + "…" : When(c.updated), sSideSub);
                if (running) { float a = 0.55f + 0.45f * Mathf.Sin((float)EditorApplication.timeSinceStartup * 5); Box(new Rect(row.xMax - 14, row.y + 12, 7, 7), new Color(accent.r, accent.g, accent.b, a), 3.5f); }

                if (e.type == EventType.MouseDown && hov && renaming != c.id)
                {
                    if (e.button == 1) { ChatMenu(c); e.Use(); }
                    else if (e.button == 0)
                    {
                        if (e.clickCount == 2) { renaming = c.id; renameText = c.Title; }
                        else { LiveAgent.Open(c); stick = true; if (full) SidebarOn = false; focusInput = true; }
                        e.Use();
                    }
                }
            }
            GUI.EndScrollView();
        }

        bool showArchived;
        void ChatMenu(LiveAgent.Chat c)
        {
            var m = new GenericMenu();
            m.AddItem(new GUIContent("Rename"), false, () => { renaming = c.id; renameText = c.Title; Repaint(); });
            if (LiveAgent.BusyIn(c)) m.AddDisabledItem(new GUIContent("Archive (the agent is working)"));
            else m.AddItem(new GUIContent(c.archived ? "Unarchive" : "Archive"), false, () => LiveAgent.Archive(c, !c.archived));
            m.AddSeparator("");
            if (LiveAgent.BusyIn(c)) m.AddDisabledItem(new GUIContent("Delete (the agent is working)"));
            else m.AddItem(new GUIContent("Delete"), false, () =>
            {
                if (EditorUtility.DisplayDialog("Delete chat?", $"“{c.Title}” will be deleted for good. What the agent changed in the project stays.", "Delete", "Cancel")) LiveAgent.Delete(c);
            });
            m.ShowAsContext();
        }

        void NewChat() { LiveAgent.NewChat(); input = ""; stick = true; focusInput = true; GUI.FocusControl(null); }

        static string When(long ticks)
        {
            var t = new DateTime(ticks); var d = DateTime.Now.Date;
            if (t.Date == d) return "today, " + t.ToString("HH:mm");
            if (t.Date == d.AddDays(-1)) return "yesterday, " + t.ToString("HH:mm");
            return t.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);
        }

        // ── conversation ──
        enum B { Me, Ai, Steps, Error, Done, Busy, Empty, Plan }
        struct Block { public B type; public int a, b; public float h, gap; public bool open; public string key; }

        void Main(Rect r, bool sideOn)
        {
            var chat = LiveAgent.Current;
            // header
            float tx = r.x + 16;
            if (!sideOn) { if (IconButton(new Rect(r.x + 8, 8, 26, 26), IconSidebar, "Show chats")) SidebarOn = true; tx = r.x + 42; }
            GUI.Label(new Rect(tx, 0, r.xMax - 72 - tx, Header), Fit(chat.Title, sTitle, r.xMax - 72 - tx), sTitle);
            var commit = new Rect(r.xMax - 64, 8, 26, 26);
            if (IconButton(commit, IconCommit, FlexGit.CanSave ? "Commit to git (no push)" : "Commit to git — only the host can in a room")) PopupWindow.Show(commit, new CommitPopup());
            if (IconButton(new Rect(r.xMax - 34, 8, 26, 26), IconPlus, "New chat")) NewChat();
            Box(new Rect(r.x, Header, r.width, 1), line, 0);

            // the input at the bottom — its height follows the text
            float boxW = Mathf.Min(r.width - 24, MaxW), boxX = r.x + (r.width - boxW) / 2;
            float lineH = sInput.lineHeight + 2;
            float th = Mathf.Clamp(sInput.CalcHeight(new GUIContent(input + " "), boxW - 28), lineH, Mathf.Max(lineH, Mathf.Min(260, r.height * 0.45f)));
            float attH = attach.Count > 0 ? 64 : 0, selH = SkillMatches().Count > 0 || Mentions().Count > 0 || NewSelection().Count > 0 ? 28 : 0;
            float boxH = 10 + selH + attH + 2 + th + 6 + 30 + 6;
            var box = new Rect(boxX, r.yMax - 12 - boxH, boxW, boxH);

            var area = new Rect(r.x, Header + 1, r.width, box.y - 8 - Header - 1);
            Messages(area, chat);
            Composer(box, th, attH, selH, chat);
        }

        void Messages(Rect area, LiveAgent.Chat chat)
        {
            var lines = chat.lines; bool busyHere = LiveAgent.BusyIn(chat);
            float cw = Mathf.Min(area.width - 40, MaxW - 16);
            // layout: blocks and their heights
            var blocks = new List<Block>();
            if (lines.Count == 0 && !busyHere) blocks.Add(new Block { type = B.Empty, h = Mathf.Max(80, area.height - 40) });
            for (int i = 0; i < lines.Count; i++)
            {
                var l = lines[i];
                if (l.kind == LiveAgent.Kind.Step)
                {
                    int j = i; while (j + 1 < lines.Count && lines[j + 1].kind == LiveAgent.Kind.Step) j++;
                    bool live = busyHere && lines.Skip(j + 1).All(x => x.queued);   // the steps of the work going on now
                    var key = chat.id + ":" + i; bool open = expanded.Contains(key);
                    int shown = open ? j - i + 1 : live ? Mathf.Min(5, j - i + 1) : 0;
                    blocks.Add(new Block { type = B.Steps, a = i, b = j, key = key, open = open || live, h = 24 + shown * 20, gap = 8 });
                    i = j; continue;
                }
                switch (l.kind)
                {
                    case LiveAgent.Kind.Me:
                    {
                        var (bw, th, fh) = MeSize(l, cw);
                        blocks.Add(new Block { type = B.Me, a = i, h = th + fh + 18 + (l.queued ? 16 : 0), gap = 18 }); break;
                    }
                    case LiveAgent.Kind.Ai:
                    {
                        var (body, q, opts) = Question(l.text);
                        bool live = q != null && i == lines.Count - 1 - lines.Skip(i + 1).Count(x => x.kind == LiveAgent.Kind.Done) && !busyHere;   // the last answer — the card is clickable
                        float h = (body.Length > 0 ? sText.CalcHeight(new GUIContent(body), cw - 24) : 0) + (q != null ? CardH(q, opts, cw - 24) + (body.Length > 0 ? 8 : 0) : 0);
                        blocks.Add(new Block { type = B.Ai, a = i, h = h, gap = 10, open = live }); break;
                    }
                    case LiveAgent.Kind.Plan:
                        blocks.Add(new Block { type = B.Plan, a = i, h = l.text.Split('\n').Length * 20 + 14, gap = 8 }); break;
                    case LiveAgent.Kind.Error:
                        blocks.Add(new Block { type = B.Error, a = i, h = TextH(l, sErr, cw - 24) + 16, gap = 10 }); break;
                    default:
                        blocks.Add(new Block { type = B.Done, a = i, h = 16, gap = 4 }); break;
                }
            }
            if (busyHere) blocks.Add(new Block { type = B.Busy, h = 22, gap = 10 });

            float total = 14; foreach (var b in blocks) total += b.gap + b.h; total += 10;
            bool bar = total > area.height; float vw = area.width - (bar ? 16 : 0);
            float x0 = (vw - cw) / 2;

            // stick to the bottom until the person scrolls up
            var newSig = chat.id + lines.Count + LiveAgent.Now + busyHere;
            if (newSig != sig) { if (stick || !newSig.StartsWith(chat.id) || !sig.StartsWith(chat.id)) scroll.y = total; sig = newSig; }
            scroll = GUI.BeginScrollView(area, scroll, new Rect(0, 0, vw, total), false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            if (Event.current.type == EventType.ScrollWheel || Paint) stick = scroll.y >= total - area.height - 24;

            bool empty = blocks.Count == 1 && blocks[0].type == B.Empty;
            float y = 14 + (!empty && total < area.height ? area.height - total : 0);
            foreach (var b in blocks)
            {
                y += b.gap;
                // off-screen messages aren't drawn (long chats stay fast)
                if (y + b.h < scroll.y - 40 || y > scroll.y + area.height + 40) { y += b.h; continue; }
                var full = new Rect(x0, y, cw, b.h);
                var l = b.type is B.Busy or B.Empty ? null : lines[b.a];
                switch (b.type)
                {
                    case B.Empty:
                    {   // welcome: the atom, the name, one line of what it does
                        float cy = y + b.h / 2 - 70;
                        IconTube(new Rect(0, cy, vw, 56), accent, 52);
                        GUI.Label(new Rect(0, cy + 60, vw, 26), "FlexLab AI", new GUIStyle(sTitle) { fontSize = 20, alignment = TextAnchor.MiddleCenter });
                        var sub = new GUIStyle(sMuted) { fontSize = 12, alignment = TextAnchor.UpperCenter };
                        var hello = "Builds and tests mechanics right in your game.\nCopy objects, components or screenshots — paste them here.";
                        GUI.Label(new Rect(x0, cy + 92, cw, sub.CalcHeight(new GUIContent(hello), cw) + 4), hello, sub);
                        break;
                    }
                    case B.Me:
                    {
                        var (bw, th, fh) = MeSize(l, cw);
                        var r = new Rect(full.xMax - bw, y, bw, th + fh + 18);
                        Box(r, bubble, 14);
                        float fx = r.x + 10;
                        foreach (var f in l.files ?? new List<string>())   // attached: thumbnails and names
                        {
                            var tex = !LiveAgent.IsObjectRef(f) && FlexSystem.IsImage(f) ? Thumb(f) : null;
                            var nm = LiveAgent.AttachName(f);
                            float w = tex != null ? 48 : Mathf.Min(140, sChip.CalcSize(new GUIContent(nm)).x + 30);
                            if (fx + w > r.xMax - 8) break;
                            var tile = new Rect(fx, r.y + 9, w, 48);
                            if (tex != null) { if (Paint) GUI.DrawTexture(tile, tex, ScaleMode.ScaleAndCrop, true, 0, Color.white, 0, 7); }
                            else
                            {
                                Box(tile, hover, 7);
                                var ir = new Rect(tile.x + 4, tile.y + 4, 18, 18); if (LiveAgent.IsObjectRef(f)) IconObject(ir, accent); else if (Directory.Exists(f)) IconFolder(ir, muted); else IconFile(ir, muted);
                                GUI.Label(new Rect(tile.x + 6, tile.y + 26, w - 10, 18), Fit(nm, sChip, w - 10), sChip);
                            }
                            if (GUI.Button(tile, GUIContent.none, GUIStyle.none)) Reveal(f);
                            fx += w + 6;
                        }
                        if (th > 0) EditorGUI.SelectableLabel(new Rect(r.x + 12, r.y + 9 + fh, bw - 24, th), l.text, sText);
                        if (l.queued) GUI.Label(new Rect(full.x, r.yMax + 2, full.xMax - full.x - 6, 14), "queued — goes right after the current work", new GUIStyle(sSideSub) { alignment = TextAnchor.MiddleRight });
                        break;
                    }
                    case B.Ai:
                    {
                        IconTube(new Rect(full.x, y, 18, 18), accent);
                        var (body, q, opts) = Question(l.text);
                        float th = body.Length > 0 ? sText.CalcHeight(new GUIContent(body), cw - 24) : 0;
                        if (th > 0) EditorGUI.SelectableLabel(new Rect(full.x + 24, y, cw - 24, th), body, sText);
                        if (q != null) Card(new Rect(full.x + 24, y + th + (th > 0 ? 8 : 0), cw - 24, CardH(q, opts, cw - 24)), q, opts, b.open);
                        break;
                    }
                    case B.Plan:
                    {   // the agent's plan: ✓ done · ● now · ○ next
                        var r = new Rect(full.x + 24, y, cw - 24, b.h);
                        Box(r, new Color(hover.r, hover.g, hover.b, 0.6f), 8);
                        float py = r.y + 7;
                        foreach (var item in l.text.Split('\n'))
                        {
                            var k = item.IndexOf('|'); var st = k > 0 ? item.Substring(0, k) : ""; var tx = k > 0 ? item.Substring(k + 1) : item;
                            bool done = st == "completed", now = st == "in_progress";
                            var ps = new GUIStyle(sStep) { fontSize = 12, normal = { textColor = done ? faint : now ? text : muted } };
                            GUI.Label(new Rect(r.x + 10, py, 16, 20), done ? "✓" : now ? "●" : "○", new GUIStyle(ps) { normal = { textColor = done ? green : now ? accent : faint } });
                            GUI.Label(new Rect(r.x + 28, py, r.width - 36, 20), Fit(tx, ps, r.width - 36), ps);
                            py += 20;
                        }
                        break;
                    }
                    case B.Error:
                        Box(full, errBg, 10);
                        EditorGUI.SelectableLabel(new Rect(full.x + 12, y + 8, cw - 24, b.h - 16), l.text, sErr);
                        break;
                    case B.Done:
                        GUI.Label(new Rect(full.x + 24, y, cw - 24, 16), "✓  " + l.text, sStep); break;
                    case B.Steps:
                        Steps(full, b, lines, busyHere && lines.Skip(b.b + 1).All(x => x.queued)); break;
                    case B.Busy:
                    {
                        float t = (float)EditorApplication.timeSinceStartup;
                        var g = new GUIStyle(sGlyph); g.normal.textColor = new Color(accent.r, accent.g, accent.b, 0.45f + 0.55f * Mathf.Abs(Mathf.Sin(t * 2.2f)));
                        IconTube(new Rect(full.x, y, 18, 18), g.normal.textColor);
                        // the current step is already in the step list — here only "thinking / writing" and how long it runs
                        var now = LiveAgent.Now ?? "thinking";
                        var lastReal = lines.LastOrDefault(x => !x.queued);
                        if (lastReal != null && lastReal.kind == LiveAgent.Kind.Step && lastReal.text == now) now = "working";
                        var dots = new string('.', 1 + (int)(t * 2.5f) % 3);
                        GUI.Label(new Rect(full.x + 24, y, cw - 24, 20), now + dots + "   " + LiveAgent.Elapsed, new GUIStyle(sStep) { fontSize = 12 });
                        break;
                    }
                }
                y += b.h;
            }
            GUI.EndScrollView();
        }

        // Text measuring is the slow part of a redraw — remember it per message and width (messages don't change).
        readonly Dictionary<(LiveAgent.Line, float), float> heights = new();
        readonly Dictionary<(LiveAgent.Line, float), (float, float, float)> sizes = new();
        float TextH(LiveAgent.Line l, GUIStyle st, float w)
        {
            if (heights.Count > 4000) heights.Clear();
            if (!heights.TryGetValue((l, w), out var h)) heights[(l, w)] = h = st.CalcHeight(new GUIContent(l.text), w);
            return h;
        }

        // ── a question from the agent: "QUESTION: …" and numbered options at the end of its answer → a card with buttons ──
        static readonly Regex QBlock = new(@"(?ms)^\s*QUESTION:\s*(.+?)\s*$\s*((?:^\s*\d+[.)]\s*.+?\s*$\s*)+)\s*\z");
        static (string body, string q, List<string> opts) Question(string t)
        {
            var m = QBlock.Match(t ?? "");
            if (!m.Success) return (t ?? "", null, null);
            var opts = Regex.Matches(m.Groups[2].Value, @"(?m)^\s*\d+[.)]\s*(.+?)\s*$").Cast<Match>().Select(x => x.Groups[1].Value).Where(x => x.Length > 0).ToList();
            return (t.Substring(0, m.Index).TrimEnd(), m.Groups[1].Value.Trim(), opts);
        }
        float CardH(string q, List<string> opts, float w) => 14 + new GUIStyle(sText) { fontStyle = FontStyle.Bold }.CalcHeight(new GUIContent(q), w - 24) + 8 + opts.Count * 32 + 8;
        void Card(Rect r, string q, List<string> opts, bool live)
        {
            Box(r, field, 12); Frame(r, live ? new Color(accent.r, accent.g, accent.b, 0.6f) : line, 12);
            var qs = new GUIStyle(sText) { fontStyle = FontStyle.Bold };
            float qh = qs.CalcHeight(new GUIContent(q), r.width - 24);
            GUI.Label(new Rect(r.x + 12, r.y + 10, r.width - 24, qh), q, qs);
            float y = r.y + 10 + qh + 8;
            for (int i = 0; i < opts.Count; i++)
            {
                var o = opts[i]; var b = new Rect(r.x + 8, y, r.width - 16, 28);
                bool hov = live && Over(b), rec = o.ToLowerInvariant().Contains("(recommended)");
                Box(b, hov ? sel : rec && live ? new Color(accent.r, accent.g, accent.b, 0.14f) : hover, 8);
                var os = new GUIStyle(sChip) { fontSize = 12, normal = { textColor = live ? (hov ? text : rec ? accent : text) : faint } };
                GUI.Label(new Rect(b.x + 10, b.y, 22, b.height), (i + 1) + ".", os);
                GUI.Label(new Rect(b.x + 30, b.y, b.width - 38, b.height), Fit(o, os, b.width - 38), os);
                if (live && GUI.Button(b, GUIContent.none, GUIStyle.none)) { LiveAgent.Ask(o.Replace("(recommended)", "").Trim()); stick = true; GUIUtility.ExitGUI(); }
                y += 32;
            }
        }

        /// A message bubble: width, text height, height of the attachments row.
        (float bw, float th, float fh) MeSize(LiveAgent.Line l, float cw)
        {
            if (sizes.Count > 4000) sizes.Clear();
            if (sizes.TryGetValue((l, cw), out var cached)) return cached;
            return sizes[(l, cw)] = MeSizeNow(l, cw);
        }
        (float bw, float th, float fh) MeSizeNow(LiveAgent.Line l, float cw)
        {
            var files = l.files ?? new List<string>();
            float fw = files.Sum(f => (FlexSystem.IsImage(f) && File.Exists(f) ? 48 : Mathf.Min(140, sChip.CalcSize(new GUIContent(LiveAgent.AttachName(f))).x + 30)) + 6) + 14;
            float bw = Mathf.Min(Mathf.Max(l.text.Length > 0 ? sText.CalcSize(new GUIContent(l.text)).x + 26 : 0, files.Count > 0 ? fw : 0), cw * 0.86f);
            float th = l.text.Length > 0 ? sText.CalcHeight(new GUIContent(l.text), bw - 24) : 0;
            float fh = files.Count > 0 ? 54 + (th > 0 ? 4 : -6) : 0;
            return (bw, th, fh);
        }

        void Steps(Rect r, Block b, List<LiveAgent.Line> lines, bool live)
        {
            int n = b.b - b.a + 1;
            var head = new Rect(r.x, r.y, r.width, 22);
            bool hov = Over(head);
            var label = (b.open ? "▾  " : "▸  ") + (live ? "working · " : "") + n + (n == 1 ? " step" : " steps");
            var st = new GUIStyle(sStep); st.normal.textColor = hov ? text : muted;
            GUI.Label(new Rect(head.x + 24, head.y, head.width - 24, 22), label, st);
            if (GUI.Button(head, GUIContent.none, GUIStyle.none)) { if (!expanded.Remove(b.key)) expanded.Add(b.key); }
            if (!b.open) return;
            bool all = expanded.Contains(b.key);
            int from = all ? b.a : Mathf.Max(b.a, b.b - 4);
            float y = r.y + 24;
            // a thin line on the left, like the steps in Claude
            int count = b.b - from + 1;
            Box(new Rect(r.x + 28, y + 2, 1, count * 20 - 4), line, 0);
            for (int i = from; i <= b.b; i++)
            {
                bool last = live && i == b.b;
                Box(new Rect(r.x + 25.5f, y + 7, 6, 6), last ? accent : faint, 3);
                var s2 = new GUIStyle(sStep); if (last) s2.normal.textColor = text;
                GUI.Label(new Rect(r.x + 40, y, r.width - 40, 20), new GUIContent(lines[i].text, lines[i].text), s2);
                y += 20;
            }
        }

        // ── input ──
        void Composer(Rect box, float th, float attH, float selH, LiveAgent.Chat chat)
        {
            var e = Event.current;
            bool busyAny = LiveAgent.Busy, busyHere = LiveAgent.BusyIn(chat);
            bool focused = GUI.GetNameOfFocusedControl() == "agentInput";
            Box(box, field, 14);
            Frame(box, focused || FlexDictation.Active ? new Color(accent.r, accent.g, accent.b, 0.7f) : line, 14);

            float top = box.y + 10;
            if (selH > 0) { var hr = new Rect(box.x + 10, top, box.width - 20, 22); if (SkillMatches().Count > 0) SkillHint(hr); else if (Mentions().Count > 0) MentionHint(hr); else SelectionHint(hr); top += selH; }
            if (attH > 0) { Attachments(new Rect(box.x + 10, top, box.width - 20, 56)); top += attH; }
            var textR = new Rect(box.x + 14, top + 2, box.width - 28, th);
            float rowY = textR.yMax + 6;

            // left: attach, model, effort, in Play
            float cx = box.x + 6;
            var plus = new Rect(cx, rowY + 2, 26, 26);
            if (IconButton(plus, IconPlus, "Add a screenshot, selected objects, files. Faster: Cmd/Ctrl+C on anything in Unity, then Cmd/Ctrl+V here — or drag it in.")) AttachMenu(plus);
            cx += 30;
            if (Chip(ref cx, rowY, LiveAgent.ModelTitle(LiveAgent.Model), "Model", out var mr)) ModelMenu(mr);
            var eff = Array.IndexOf(LiveAgent.Efforts, LiveAgent.Effort); if (eff < 0) eff = 2;
            if (Chip(ref cx, rowY, LiveAgent.EffortTitles[eff], "Effort: how long it thinks", out var er)) EffortMenu(er);
            if (EditorApplication.isPlaying)
            {
                Box(new Rect(cx + 4, rowY + 12, 6, 6), green, 3);
                GUI.Label(new Rect(cx + 15, rowY, 60, 30), new GUIContent("Play", "The game is running — the agent edits code live, no recompile"), sChip);
                cx += 50;
            }
            if (LiveAgent.Note is string note)
            {
                var ns = new GUIStyle(sChip) { alignment = TextAnchor.MiddleCenter }; ns.normal.textColor = accent;
                GUI.Label(new Rect(cx + 2, rowY + 3, 22, 24), new GUIContent("⚠", note), ns);
                cx += 24;
            }

            // right: send / stop, then the mic
            var sb = new Rect(box.xMax - 8 - 30, rowY, 30, 30);
            bool has = input.Trim().Length > 0 || attach.Count > 0;
            bool can = has && (!busyAny || busyHere);   // while it works here, the message waits and goes next; during dictation — sends what is heard
            if (busyHere && !has)
            {
                bool hov = Over(sb);
                Box(sb, hov ? Color.Lerp(text, accent, 0.3f) : text, 15);
                Box(Center(sb, 10, 10), field, 2);
                if (GUI.Button(sb, new GUIContent("", "Stop the agent"), GUIStyle.none)) LiveAgent.Stop();
            }
            else
            {
                bool hov = Over(sb) && can;
                Box(sb, can ? (hov ? Color.Lerp(accent, Color.white, 0.12f) : accent) : new Color(muted.r, muted.g, muted.b, 0.3f), 15);
                GUI.Label(new Rect(sb.x, sb.y - 1, sb.width, sb.height), "↑", sArrow);
                if (GUI.Button(sb, new GUIContent("", busyHere ? "Send — it goes right after the current work" : "Send (Enter). New line: Shift+Enter"), GUIStyle.none) && can) Send();
            }
            var mic = new Rect(sb.x - 34, rowY + 2, 26, 26);
            if (e.type == EventType.ContextClick && mic.Contains(e.mousePosition)) { LanguageMenu(); e.Use(); }   // right-click: the language
            if (FlexDictation.Active)
            {   // listening: an orange circle that breathes; click — stop, the text stays in the input
                float a = 0.5f + 0.5f * Mathf.Sin((float)EditorApplication.timeSinceStartup * (FlexDictation.Listening ? 5 : 10));
                if (FlexDictation.Listening) { float sz = 22 + 6 * a; Box(Center(mic, sz, sz), new Color(accent.r, accent.g, accent.b, 0.2f + 0.25f * a), sz / 2); }
                Box(Center(mic, 20, 20), new Color(accent.r, accent.g, accent.b, FlexDictation.Listening ? 1 : 0.4f + 0.4f * a), 10);
                IconMic(mic, Color.white);
                if (GUI.Button(mic, new GUIContent("", "Stop dictation"), GUIStyle.none)) FlexDictation.Stop();
            }
            else if (IconButton(mic, IconMic, $"Dictate ({LanguageName()}) — speak, click again when done. Right-click: language"))
            { dictBase = input; FlexDictation.Start(); }

            // subscription limits (or what dictation is doing), between the chips and the mic
            var mid = new Rect(cx + 6, rowY, mic.x - 8 - cx - 6, 30);
            if (FlexDictation.Active || FlexDictation.Status.Length > 0)
            {
                var msg = FlexDictation.Active ? (FlexDictation.Transcribing ? "turning speech into text…" : FlexDictation.Listening ? (FlexDictation.Batch ? "listening · click the mic when done" : "listening · " + LanguageName()) : "starting dictation…") : FlexDictation.Status;
                var ds = new GUIStyle(sChip) { alignment = TextAnchor.MiddleRight }; ds.normal.textColor = FlexDictation.Active ? accent : errText;
                GUI.Label(mid, new GUIContent(Fit(msg, ds, mid.width), msg), ds);
                if (!FlexDictation.Active && GUI.Button(mid, GUIContent.none, GUIStyle.none)) FlexDictation.ClearStatus();   // a problem line: click hides it
            }
            else Usage(mid);

            // Enter sends, Shift+Enter is a new line. Unity's own field ends editing on Shift+Enter, so the new line is put in here.
            // A key press comes as two events (the key, then the character) — act on the first, swallow the second.
            if (focused && e.type == EventType.KeyDown)
            {
                bool enterKey = e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter, enterChar = e.keyCode == KeyCode.None && (e.character == '\n' || e.character == '\r');
                if (enterKey || enterChar)
                {
                    bool first = enterKey || !enterSeen; enterSeen = enterKey;
                    if (first)
                    {
                        if (e.shift || e.alt) { if (FieldEditor() is TextEditor te) { te.ReplaceSelection("\n"); input = te.text; } }
                        else if (can) Send();
                    }
                    e.Use();
                }
            }

            if (input.Length == 0 && Paint)
                GUI.Label(textR, busyAny && !busyHere ? $"FlexLab AI is busy in “{LiveAgent.RunChat?.Title}”…" : busyHere ? "Add something — it goes right after…" : "Describe a task or ask a question", sHint);
            // Cmd/Ctrl+V: files copied in Finder/Explorer or a picture (screenshot) → attached; text pastes as usual
            if (focused && e.type == EventType.ExecuteCommand && e.commandName == "Paste")
            {
                if (PasteThings()) e.Use();
            }
            // the field also takes Cmd/Ctrl+V as a key press: files or a picture → chips, not their names as text
            if (focused && e.type == EventType.KeyDown && e.keyCode == KeyCode.V && (e.command || e.control) && !e.shift && !e.alt && FlexSystem.ClipboardHasFilesOrImage())
            {
                if (PasteThings()) e.Use();
            }
            // text put in from outside (dictation): while the field has the cursor Unity keeps its own copy of the text and
            // would put the old one back — let go of the field first, then give the cursor back at the end of the text
            if (releaseInput)
            {
                releaseInput = false;
                if (GUI.GetNameOfFocusedControl() == "agentInput" || EditorGUIUtility.editingTextField) { GUIUtility.keyboardControl = 0; EditorGUIUtility.editingTextField = false; }
                if (!FlexDictation.Active) focusInput = true;
            }
            GUI.SetNextControlName("agentInput");
            bool clickIn = e.type == EventType.MouseDown && e.button == 0 && textR.Contains(e.mousePosition);
            var typed = EditorGUI.TextArea(textR, input, sInput);
            if (typed != input) input = typed;
            if (clickIn) SelectAllOnClick(false);   // Unity selects all the text on the first click into a field — not in a chat
            inputRect = textR;
            if (caretToEnd && GUI.GetNameOfFocusedControl() == "agentInput")
            {   // focusing selects all the text — one key press would wipe it; put the cursor at the end instead
                caretToEnd = false;
                if (FieldEditor() is TextEditor te) { te.text = input; te.MoveTextEnd(); }
            }
            if (focusInput && e.type == EventType.Repaint) { focusInput = false; EditorGUI.FocusTextInControl("agentInput"); caretToEnd = true; Repaint(); }
            // a click on an empty spot of the box focuses the input
            if (e.type == EventType.MouseDown && box.Contains(e.mousePosition)) { EditorGUI.FocusTextInControl("agentInput"); caretToEnd = true; e.Use(); }
        }

        /// Cmd/Ctrl+V: things copied in Unity (Cmd+C in Hierarchy, Scene, Project), files copied in Finder/Explorer or
        /// a picture → chips above the text. False — there is only text, paste it as usual.
        bool PasteThings()
        {
            var got = FlexCopy.Pasted();
            if (got.Count == 0) got = FlexSystem.ClipboardFiles(LiveAgent.AttachDir);
            if (got.Count == 0) return false;
            AddFiles(got); focusInput = true; return true;
        }

        /// What dictation hears goes into the input as you speak (after what was already typed).
        string dictBase = ""; bool releaseInput, caretToEnd, enterSeen; Rect inputRect;
        const System.Reflection.BindingFlags Internal = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        /// The text editor behind Unity's editor text fields (the one in focus).
        static TextEditor FieldEditor() => (typeof(EditorGUI).GetField("s_RecycledEditorInternal", Internal) ?? typeof(EditorGUI).GetField("s_RecycledEditor", Internal))?.GetValue(null) as TextEditor;
        static void SelectAllOnClick(bool on) => typeof(EditorGUI).GetField("s_SelectAllOnMouseUp", Internal)?.SetValue(null, on);
        bool sendAfterDictation;   // Send pressed while Groq dictation records: send once its text is in
        bool dropDictation;   // sent during dictation: what it still hears afterwards doesn't come back into the empty input
        void OnDictation()
        {
            static string Join(string a, string b) => b.Length == 0 ? a : a.Length == 0 ? b : a + (a.EndsWith(" ") || a.EndsWith("\n") ? "" : " ") + b;
            if (dropDictation) { if (FlexDictation.TakeFinished() != null || !FlexDictation.Active) dropDictation = false; Repaint(); return; }
            var fin = FlexDictation.TakeFinished();
            if (fin != null) { input = Join(dictBase, fin); dictBase = input; releaseInput = true; if (sendAfterDictation) { sendAfterDictation = false; if (fin.Length > 0 || FlexDictation.Status.Length == 0) Send(); } }   // failed — keep the text, the problem shows
            else if (sendAfterDictation && !FlexDictation.Active) sendAfterDictation = false;
            else if (FlexDictation.Active) { input = Join(dictBase, FlexDictation.Live); releaseInput = true; }
            Repaint();
        }
        static string LanguageName() => FlexDictation.Languages.FirstOrDefault(l => l.code == FlexDictation.Language).name ?? FlexDictation.Language;
        static void LanguageMenu()
        {
            var m = new GenericMenu();
            foreach (var (code, name) in FlexDictation.Languages) m.AddItem(new GUIContent(name), FlexDictation.Language == code, () => FlexDictation.Language = code);
            m.ShowAsContext();
        }

        /// "5-hour 4% · Week 28%" — the details (when each resets) in the tooltip; a click refreshes.
        void Usage(Rect r)
        {
            var limits = LiveAgent.Limits;
            if (limits.Count == 0 || r.width < 40) return;
            var tip = string.Join("\n", limits.Select(l => $"{l.name}: {l.used}% used" + (l.resets != null ? " · resets " + l.resets : ""))) + "\n(click to refresh)";
            var main = limits.Where(l => l.name == "5-hour" || l.name == "Week").ToList(); if (main.Count == 0) main = limits.Take(1).ToList();
            var full = string.Join(" · ", main.Select(l => $"{l.name} {l.used}%"));
            var worst = limits.Max(l => l.used);
            var st = new GUIStyle(sChip) { alignment = TextAnchor.MiddleRight }; st.normal.textColor = worst >= 80 ? accent : faint;
            var label = st.CalcSize(new GUIContent(full)).x <= r.width ? full : worst + "%";
            if (st.CalcSize(new GUIContent(label)).x > r.width) return;
            GUI.Label(r, new GUIContent(label, tip), st);
            if (GUI.Button(r, new GUIContent("", tip), GUIStyle.none)) LiveAgent.RefreshInfo(true);
        }

        // ── what can go into the chat ──
        /// Scene objects selected in Hierarchy / Scene view that aren't attached yet.
        static List<GameObject> SelectedObjects() => Selection.gameObjects.Where(g => g != null && g.scene.IsValid()).ToList();
        // what is selected, worked out once per selection change (not on every redraw — typing must stay instant)
        List<GameObject> selCache; int selAttachCount = -1;
        List<GameObject> NewSelection()
        {
            if (selCache == null || selAttachCount != attach.Count)
            { selCache = SelectedObjects().Where(g => !attach.Contains(LiveAgent.ObjectRef(g))).ToList(); selAttachCount = attach.Count; }
            return selCache.Where(g => g != null).ToList();
        }
        void SelectionChanged() { selCache = null; Repaint(); }

        /// Typing "/…" — the matching skills of Claude Code; a click puts "/name " into the input.
        List<string> SkillMatches()
        {
            var t = input.TrimStart();
            if (!t.StartsWith("/") || t.Contains(' ') || t.Contains('\n')) return new List<string>();
            var q = t.Substring(1).ToLowerInvariant();
            return LiveAgent.Skills.Where(n => n.ToLowerInvariant().Contains(q)).OrderBy(n => n.ToLowerInvariant().StartsWith(q) ? 0 : 1).ThenBy(n => n.Length).Take(8).ToList();
        }
        void SkillHint(Rect r)
        {
            float x = r.x;
            foreach (var n in SkillMatches())
            {
                var st = new GUIStyle(sChip) { alignment = TextAnchor.MiddleCenter };
                float w = st.CalcSize(new GUIContent("/" + n)).x + 16;
                if (x + w > r.xMax) break;
                var chip = new Rect(x, r.y, w, r.height);
                bool hov = Over(chip);
                Box(chip, hov ? sel : hover, 11); st.normal.textColor = hov ? text : muted;
                GUI.Label(chip, "/" + n, st);
                if (GUI.Button(chip, GUIContent.none, GUIStyle.none)) { input = "/" + n + " "; releaseInput = true; }
                x += w + 6;
            }
        }

        // ── "@" — mention an object in the scene, then one of its components ──
        GameObject mentionObj; string mentionQuery; List<GameObject> mentionCache = new();
        static readonly Regex AtWord = new(@"@([^\s@]*)$");
        static string PathOf(GameObject g) => global::Hot.PathOf(g);
        List<(string label, string tip, Action pick)> Mentions()
        {
            var res = new List<(string, string, Action)>();
            var m = AtWord.Match(input);
            if (!m.Success) { mentionObj = null; return res; }
            var q = m.Groups[1].Value;
            void Take(string reference) { input = input.Substring(0, m.Index).TrimEnd(); mentionObj = null; releaseInput = true; AddFiles(new[] { reference }); }
            if (mentionObj)
            {   // the object is chosen — the whole object or one of its components
                var go = mentionObj;
                res.Add(("whole " + go.name, PathOf(go), () => Take(LiveAgent.ObjectRef(go))));
                foreach (var c in go.GetComponents<Component>().Where(c => c))
                    res.Add((c.GetType().Name, $"{c.GetType().Name} on {PathOf(go)} (with its field values)", () => Take(LiveAgent.ObjectRef(go, c))));
                return res;
            }
            if (q != mentionQuery)
            {   // look through the scene only when the typed name changes
                mentionQuery = q; var ql = q.ToLowerInvariant();
                mentionCache = UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                    .Where(t => t.gameObject.scene.IsValid() && (ql.Length == 0 || t.name.ToLowerInvariant().Contains(ql)))
                    .OrderBy(t => t.name.ToLowerInvariant().StartsWith(ql) ? 0 : 1).ThenBy(t => t.name.Length).Take(8).Select(t => t.gameObject).ToList();
            }
            foreach (var go in mentionCache.Where(g => g))
            {
                var g = go;
                res.Add((PathOf(g).Split('/').Last(), PathOf(g) + " — click, then pick a component", () => { mentionObj = g; Repaint(); }));
            }
            return res;
        }
        void MentionHint(Rect r)
        {
            float x = r.x;
            if (mentionObj) { GUI.Label(new Rect(x, r.y, 14, r.height), "@", new GUIStyle(sChip) { normal = { textColor = accent } }); x += 14; }
            foreach (var (label, tip, pick) in Mentions())
            {
                var st = new GUIStyle(sChip) { alignment = TextAnchor.MiddleCenter };
                float w = st.CalcSize(new GUIContent(label)).x + 16;
                if (x + w > r.xMax) break;
                var chip = new Rect(x, r.y, w, r.height);
                bool hov = Over(chip);
                Box(chip, hov ? sel : hover, 11); st.normal.textColor = hov ? text : muted;
                GUI.Label(chip, new GUIContent(label, tip), st);
                if (GUI.Button(chip, GUIContent.none, GUIStyle.none)) { pick(); GUIUtility.ExitGUI(); }
                x += w + 6;
            }
        }

        /// "+ Player, Gun" above the text: one click and the selected objects are in the message.
        void SelectionHint(Rect r)
        {
            var sel = NewSelection(); if (sel.Count == 0) return;
            var label = "+  " + string.Join(", ", sel.Take(3).Select(g => g.name)) + (sel.Count > 3 ? $" +{sel.Count - 3}" : "");
            var st = new GUIStyle(sChip); float w = Mathf.Min(r.width, st.CalcSize(new GUIContent(label)).x + 20);
            var chip = new Rect(r.x, r.y, w, r.height);
            bool hov = Over(chip);
            Box(chip, hov ? sel_ : hover, 11);
            st.normal.textColor = hov ? text : muted; st.alignment = TextAnchor.MiddleCenter;
            GUI.Label(chip, new GUIContent(Fit(label, st, w - 16), "Add what is selected in the scene to the message"), st);
            if (GUI.Button(chip, GUIContent.none, GUIStyle.none)) AddFiles(sel.Select(LiveAgent.ObjectRef));
        }
        static Color sel_ => FlexUI.sel;

        /// Attached things above the text: pictures as thumbnails, scene objects, files and folders as tiles; × removes.
        void Attachments(Rect r)
        {
            float x = r.x;
            foreach (var f in attach.ToList())
            {
                bool obj = LiveAgent.IsObjectRef(f), img = !obj && FlexSystem.IsImage(f), dir = !obj && Directory.Exists(f);
                var name = LiveAgent.AttachName(f);
                float w = img ? 56 : Mathf.Min(150, sChip.CalcSize(new GUIContent(name)).x + 36);
                if (x + w > r.xMax) break;
                var tile = new Rect(x, r.y, w, 56);
                var tex = img ? Thumb(f) : null;
                if (tex != null) { if (Paint) GUI.DrawTexture(tile, tex, ScaleMode.ScaleAndCrop, true, 0, Color.white, 0, 8); Frame(tile, line, 8); }
                else
                {
                    Box(tile, hover, 8); Frame(tile, line, 8);
                    var ir = new Rect(tile.x + 6, tile.y + 6, 20, 20);
                    if (obj) IconObject(ir, accent); else if (dir) IconFolder(ir, muted); else IconFile(ir, muted);
                    GUI.Label(new Rect(tile.x + 8, tile.y + 30, w - 14, 18), Fit(name, sChip, w - 14), sChip);
                }
                if (Over(tile))
                {
                    var x0 = new Rect(tile.xMax - 18, tile.y + 2, 16, 16);
                    Box(x0, new Color(0, 0, 0, 0.65f), 8); IconClose(x0, Color.white);
                    if (GUI.Button(x0, GUIContent.none, GUIStyle.none)) attach.Remove(f);
                }
                if (GUI.Button(tile, GUIContent.none, GUIStyle.none)) Reveal(f);   // click: select it in Hierarchy / Scene (or Project)
                x += w + 6;
            }
        }

        /// Show an attached thing in Unity: a scene object (or a component's object) — selected in Hierarchy and the Scene view;
        /// a project file — in Project; anything else — in Finder / Explorer.
        static void Reveal(string a)
        {
            if (LiveAgent.IsObjectRef(a))
            {
                var f = a.Substring(4).Split('|'); var pi = f[1].Split(new[] { "@@" }, StringSplitOptions.None);
                GameObject go = null;
                if (pi.Length > 1 && int.TryParse(pi[1], out var id)) go = global::Hot.Obj(id);
                if (!go) go = global::Hot.Find(pi[0]);
                if (!go) return;
                Selection.activeGameObject = go;
                EditorGUIUtility.PingObject(go);
                if (SceneView.lastActiveSceneView != null) SceneView.lastActiveSceneView.FrameSelected();
                return;
            }
            var root = Path.GetFullPath(".") + Path.DirectorySeparatorChar;
            var asset = a.StartsWith(root) ? a.Substring(root.Length).Replace('\\', '/') : null;
            var o = asset != null ? AssetDatabase.LoadMainAssetAtPath(asset) : null;
            if (o != null) { Selection.activeObject = o; EditorGUIUtility.PingObject(o); }
            else if (File.Exists(a) || Directory.Exists(a)) EditorUtility.RevealInFinder(a);
        }

        internal static Texture2D Thumb(string path)
        {
            if (thumbs.TryGetValue(path, out var t) && t != null) return t;
            if (!File.Exists(path)) return null;
            Texture2D big = null;
            try
            {
                big = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!big.LoadImage(File.ReadAllBytes(path))) return null;
                // a small copy (a full screenshot is tens of MB in memory)
                float k = Mathf.Min(1, 192f / Mathf.Max(big.width, big.height));
                int w = Mathf.Max(1, (int)(big.width * k)), h = Mathf.Max(1, (int)(big.height * k));
                var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
                var prev = RenderTexture.active; Graphics.Blit(big, rt); RenderTexture.active = rt;
                t = new Texture2D(w, h, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                t.ReadPixels(new Rect(0, 0, w, h), 0, 0); t.Apply(false, true);
                RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt);
            }
            catch { return null; }
            finally { if (big) DestroyImmediate(big); }
            return thumbs[path] = t;
        }
        [InitializeOnLoadMethod] static void FreeThumbs() => AssemblyReloadEvents.beforeAssemblyReload += () => { foreach (var t in thumbs.Values) if (t) DestroyImmediate(t); thumbs.Clear(); };

        void AttachMenu(Rect r)
        {
            var m = new GenericMenu();
            m.AddItem(new GUIContent("Screenshot — select an area"), false, AreaShot);
            var sel = SelectedObjects();
            if (sel.Count > 0) m.AddItem(new GUIContent($"Selected objects ({string.Join(", ", sel.Take(2).Select(g => g.name))}{(sel.Count > 2 ? "…" : "")})"), false, () => AddFiles(sel.Select(LiveAgent.ObjectRef)));
            else m.AddDisabledItem(new GUIContent("Selected objects (select in Hierarchy or Scene)"));
            m.AddSeparator("");
            m.AddItem(new GUIContent("Files…"), false, () => { var f = EditorUtility.OpenFilePanel("Attach a file", "", ""); if (!string.IsNullOrEmpty(f)) AddFiles(new[] { f }); });
            m.AddItem(new GUIContent("Folder…"), false, () => { var f = EditorUtility.OpenFolderPanel("Attach a folder", "", ""); if (!string.IsNullOrEmpty(f)) AddFiles(new[] { f }); });
            m.DropDown(r);
        }

        /// Screenshot of any area of the screen (Unity, the game, a reference in the browser): macOS — the usual area capture,
        /// Windows — the Snipping Tool; the picture comes into the message.
        void AreaShot()
        {
            Directory.CreateDirectory(LiveAgent.AttachDir);
            var path = Path.GetFullPath(Path.Combine(LiveAgent.AttachDir, $"shot-{DateTime.Now:HHmmss}.png"));
            if (Application.platform == RuntimePlatform.OSXEditor)
            {
                var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/sbin/screencapture", $"-i -x \"{path}\"") { UseShellExecute = false });
                EditorApplication.update += Wait;
                void Wait() { if (p != null && !p.HasExited) return; EditorApplication.update -= Wait; if (File.Exists(path)) { AddFiles(new[] { path }); focusInput = true; Focus(); } }
            }
            else
            {
                // Windows: Snipping Tool puts the picture on the clipboard — wait until the clipboard changes (up to a minute)
                var before = FlexSystem.ClipboardVersion();
                Application.OpenURL("ms-screenclip:");
                var t0 = EditorApplication.timeSinceStartup;
                EditorApplication.update += Poll;
                void Poll()
                {
                    if (EditorApplication.timeSinceStartup - t0 > 60) { EditorApplication.update -= Poll; return; }
                    if (FlexSystem.ClipboardVersion() == before) return;
                    EditorApplication.update -= Poll;
                    var got = FlexSystem.ClipboardFiles(LiveAgent.AttachDir).Where(FlexSystem.IsImage).ToList();
                    if (got.Count > 0) { AddFiles(got); focusInput = true; Focus(); }
                }
            }
        }

        bool Chip(ref float x, float y, string label, string tip, out Rect r)
        {
            float lw = sChip.CalcSize(new GUIContent(label)).x;
            r = new Rect(x, y + 3, lw + 26, 24); x += r.width + 2;
            bool hov = Over(r);
            if (hov) Box(r, hover, 7);
            var st = new GUIStyle(sChip); st.normal.textColor = hov ? text : muted;
            GUI.Label(new Rect(r.x + 8, r.y, lw + 4, r.height), label, st);
            GUI.Label(new Rect(r.x + 8 + lw + 3, r.y, 12, r.height), "▾", st);
            return GUI.Button(r, new GUIContent("", tip), GUIStyle.none);
        }

        static void ModelMenu(Rect r)
        {
            var m = new GenericMenu();
            foreach (var v in LiveAgent.Models) m.AddItem(new GUIContent(LiveAgent.ModelTitle(v)), LiveAgent.Model == v, () => LiveAgent.Model = v);
            m.AddSeparator("");
            m.AddItem(new GUIContent("Full access — your apps, MCP servers, any command"), LiveAgent.FullAccess, () => LiveAgent.FullAccess = !LiveAgent.FullAccess);
            var older = LiveAgent.OlderModels();
            if (older.Count > 0) m.AddSeparator("");
            foreach (var v in older) m.AddItem(new GUIContent("More models/" + LiveAgent.ModelTitle(v)), LiveAgent.Model == v, () => LiveAgent.Model = v);
            m.DropDown(r);
        }
        static void EffortMenu(Rect r)
        {
            var m = new GenericMenu();
            for (int i = 0; i < LiveAgent.Efforts.Length; i++) { var v = LiveAgent.Efforts[i]; m.AddItem(new GUIContent(LiveAgent.EffortTitles[i]), LiveAgent.Effort == v, () => LiveAgent.Effort = v); }
            m.DropDown(r);
        }

        void Send()
        {
            // Groq: the words come only after the recording ends — stop it, wait for the text, then send everything
            if (FlexDictation.Active && FlexDictation.Batch) { sendAfterDictation = true; FlexDictation.Stop(); return; }
            var t = input.Trim(); if (t.Length == 0 && attach.Count == 0) return;
            if (FlexDictation.Active) { dropDictation = true; FlexDictation.Stop(); }   // send right away, dictation goes off
            LiveAgent.Ask(t, attach.ToList()); input = ""; attach.Clear(); stick = true;
            GUI.FocusControl(null); focusInput = true;   // so the field picks up the empty text
        }

        // ── no Claude Code ──
        void Setup(Rect r, string problem)
        {
            float w = Mathf.Min(r.width - 32, 380);
            var card = new Rect(r.center.x - w / 2, Mathf.Max(24, r.center.y - 130), w, 230);
            IconTube(new Rect(card.x, card.y, w, 50), accent, 44);
            GUI.Label(new Rect(card.x, card.y + 56, w, 22), "Connect the agent", new GUIStyle(sTitle) { fontSize = 15, alignment = TextAnchor.MiddleCenter });
            var body = new GUIStyle(sMuted) { fontSize = 12, alignment = TextAnchor.UpperCenter };
            GUI.Label(new Rect(card.x, card.y + 84, w, 54), problem + "\nInstall the Claude app and sign in to your subscription — the agent will show up here.", body);
            if (Pill(new Rect(card.x + 20, card.y + 146, w - 40, 34), "Download Claude", true)) Application.OpenURL("https://claude.ai/download");
            if (Pill(new Rect(card.x + 20, card.y + 188, w - 40, 30), "Check again", false)) LiveAgent.Recheck();
        }
    }
}
