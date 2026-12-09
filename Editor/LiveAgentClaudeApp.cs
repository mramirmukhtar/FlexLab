using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    // One conversation, two places: a FlexLab AI chat and the Claude desktop app (Code tab) — or a terminal — take turns on the
    // same Claude Code conversation. Never both at once: whoever goes on first lets the other's idle process go (it remembers only
    // its own turns) and points the transcript's "go on from here" mark at the true last turn, so every side has every turn.
    public static partial class LiveAgent
    {
        static string ConfigDir
        {
            get
            {
                var d = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
                return !string.IsNullOrEmpty(d) ? d : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
            }
        }
        /// Claude Code's folder name for a project: its path with every character but letters and digits as "-".
        static string ProjectDirName(string root) => Regex.Replace(root, "[^a-zA-Z0-9]", "-");
        static string OwnTranscripts => Path.Combine(ConfigDir, "projects", ProjectDirName(Path.GetFullPath(".")));

        static readonly Dictionary<string, (string file, double at)> transcripts = new();
        /// The conversation's transcript: this project's folder first (quick), then any project's.
        static string TranscriptOf(string session)
        {
            if (string.IsNullOrEmpty(session)) return null;
            var now = EditorApplication.timeSinceStartup;
            if (transcripts.TryGetValue(session, out var t) && (t.file != null ? File.Exists(t.file) : now - t.at < 30)) return t.file;
            var mine = Path.Combine(OwnTranscripts, session + ".jsonl");
            var f = File.Exists(mine) ? mine : SessionFile(session);
            transcripts[session] = (f, now);
            return f;
        }
        static long Length(string f) { try { return new FileInfo(f).Length; } catch { return 0; } }

        /// `count` bytes of a file from `from`, up to the last whole line; `end`: where that is.
        static string ReadSpan(string f, long from, long count, out long end)
        {
            end = from;
            try
            {
                using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                from = Math.Max(0, Math.Min(from, fs.Length)); count = Math.Min(count, fs.Length - from);
                var b = new byte[count]; fs.Seek(from, SeekOrigin.Begin);
                int n = 0; while (n < b.Length) { int r = fs.Read(b, n, b.Length - n); if (r <= 0) break; n += r; }
                int last = Array.LastIndexOf(b, (byte)'\n', Math.Max(0, n - 1));
                if (last < 0) return "";
                end = from + last + 1;
                return Encoding.UTF8.GetString(b, 0, last);
            }
            catch { return ""; }
        }

        // ── who else has the conversation open: Claude Code's own list of its running processes (<config>/sessions/<pid>.json) ──
        class Holder { public int pid; public long startedAt; public string status, entrypoint; }
        static List<Holder> HoldersOf(string session)
        {
            var list = new List<Holder>();
            var dir = Path.Combine(ConfigDir, "sessions");
            if (string.IsNullOrEmpty(session) || !Directory.Exists(dir)) return list;
            foreach (var f in Directory.GetFiles(dir, "*.json"))
            {
                JObject j; try { var s = File.ReadAllText(f); if (!s.Contains(session)) continue; j = JObject.Parse(s); } catch { continue; }
                if ((string)j["sessionId"] != session || (int?)j["pid"] is not int pid || !ProcessAlive(pid)) continue;
                list.Add(new Holder { pid = pid, startedAt = (long?)j["startedAt"] ?? 0, status = (string)j["status"] ?? "idle", entrypoint = (string)j["entrypoint"] ?? "" });
            }
            return list;
        }
        static bool ProcessAlive(int pid) { try { return !Process.GetProcessById(pid).HasExited; } catch { return false; } }
        // FlexLab AI's own processes say "sdk-cli"; the desktop app's "claude-desktop"; a terminal's "cli"
        static bool Ours(Holder h) => h.entrypoint == "sdk-cli";
        static string Where(string entrypoint) => entrypoint == "claude-desktop" ? "the Claude app" : entrypoint == "cli" ? "a terminal" : "another Claude Code";

        /// Other sides let go: the Claude app's idle process ends (the app starts it again from the transcript at its next
        /// message), processes that are going are waited for (one that goes writes its own, maybe old, "go on from here" mark),
        /// then the mark is set to the conversation's true last turn. A terminal's process is left alone.
        static void Settle(string session, string f)
        {
            foreach (var h in HoldersOf(session).Where(h => h.entrypoint == "claude-desktop" && h.status == "idle"))
                try { Process.GetProcessById(h.pid).Kill(); } catch { }
            var until = DateTime.Now.AddSeconds(3);
            while (DateTime.Now < until && HoldersOf(session).Any(h => h.entrypoint != "cli")) Thread.Sleep(50);
            // a process leaves the list before its last lines are written: the transcript has to be quiet a moment too
            long len = Length(f); var quiet = DateTime.Now; until = DateTime.Now.AddSeconds(3);
            while (DateTime.Now < until && (DateTime.Now - quiet).TotalMilliseconds < 600)
            {
                Thread.Sleep(100);
                var now = Length(f); if (now != len) { len = now; quiet = DateTime.Now; }
            }
            MarkLast(f, session);
        }

        /// The transcript's "go on from here" mark (Claude Code resumes at the last one) on its last message.
        static void MarkLast(string f, string session)
        {
            string leaf = null; long len = Length(f);
            for (long back = 1 << 20; leaf == null && back < (64L << 20); back *= 4)
            {
                var text = ReadSpan(f, Math.Max(0, len - back), Math.Min(back, len), out _);
                foreach (var line in text.Split('\n').Reverse())
                {
                    if (!line.Contains("\"parentUuid\"") || !line.Contains("\"uuid\"")) continue;
                    JObject o; try { o = JObject.Parse(line); } catch { continue; }
                    if ((bool?)o["isSidechain"] == true || (string)o["uuid"] is not string u) continue;
                    leaf = u; break;
                }
                if (back >= len) break;
            }
            if (leaf == null) return;
            try { File.AppendAllText(f, new JObject { ["type"] = "last-prompt", ["leafUuid"] = leaf, ["sessionId"] = session }.ToString(Newtonsoft.Json.Formatting.None) + "\n"); } catch { }
        }

        /// The chat's title in the Claude app's list (it reads the transcript's own title line).
        static void WriteTitle(Chat chat)
        {
            if (chat == null || string.IsNullOrWhiteSpace(chat.title) || TranscriptOf(chat.session) is not string f) return;
            try { File.AppendAllText(f, new JObject { ["type"] = "custom-title", ["customTitle"] = chat.Title, ["sessionId"] = chat.session }.ToString(Newtonsoft.Json.Formatting.None) + "\n"); } catch { }
        }

        // ── a chat's conversation belongs to its own project folder ──
        /// The folder the conversation was started in (its transcript says), or null.
        static string FolderOf(string f)
        {
            var head = ReadSpan(f, 0, 256 << 10, out _);
            var m = Regex.Match(head, "\"cwd\":(\"(?:[^\"\\\\]|\\\\.)*\")");
            try { return m.Success ? JToken.Parse(m.Groups[1].Value).ToString() : null; } catch { return null; }
        }
        static bool SamePath(string a, string b)
        {
            string N(string p) => Path.GetFullPath(p).Replace('\\', '/').TrimEnd('/');
            try { return string.Equals(N(a), N(b), Application.platform == RuntimePlatform.OSXEditor || Application.platform == RuntimePlatform.WindowsEditor ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal); }
            catch { return false; }
        }
        /// A chat that came with a copied Library holds another folder's conversation: it goes on here as its own copy (in this
        /// project's folder, so the Claude app opens it here); the other folder's conversation stays as it was.
        static readonly HashSet<string> here = new();   // conversations already known to be this folder's
        static bool MoveHere(Chat chat)
        {
            if (here.Contains(chat.session)) return false;
            var f = TranscriptOf(chat.session); if (f == null) return false;
            var root = Path.GetFullPath("."); var from = FolderOf(f);
            if (from == null || SamePath(from, root)) { here.Add(chat.session); return false; }
            if (RunOf(chat) is Run run) { Kill(run); Forget(run); SaveRuns(); }
            var id = Guid.NewGuid().ToString(); var dir = OwnTranscripts;
            string Json(string s) => new JValue(s).ToString(Newtonsoft.Json.Formatting.None);
            try
            {
                Directory.CreateDirectory(dir);
                var to = Path.Combine(dir, id + ".jsonl");
                using (var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                using (var w = new StreamWriter(to, false, new UTF8Encoding(false)))
                {
                    string line, sOld = "\"sessionId\":\"" + chat.session + "\"", sNew = "\"sessionId\":\"" + id + "\"", cOld = "\"cwd\":" + Json(from), cNew = "\"cwd\":" + Json(root);
                    while ((line = r.ReadLine()) != null) w.Write(line.Replace(sOld, sNew).Replace(cOld, cNew) + "\n");
                }
                Add(chat, Kind.Done, $"Came from {Path.GetFileName(from.TrimEnd('/', '\\'))}: goes on here as its own copy");   // a Library copied from another folder
                chat.session = id; here.Add(id); transcripts.Remove(id);
                MarkLast(to, id); chat.seen = Length(to); Save(chat);
                return true;
            }
            catch (Exception e) { Debug.LogWarning("[flexlab] couldn't move the conversation into this project: " + e.Message); return false; }
        }

        // ── turns added outside FlexLab come into the chat ──
        /// What the Claude app or a terminal added to the conversation since the chat last saw it, as chat lines. Returns how many turns.
        static int CatchUp(Chat chat, string f, long from = -1)
        {
            long len = Length(f);
            if (from < 0)
            {
                if (chat.seen <= 0 || chat.seen > len) { if (chat.seen != len) { chat.seen = len; Save(chat); } return 0; }   // first look (or a new file): from now on
                if (chat.seen == len) return 0;
                from = chat.seen;
            }
            var text = ReadSpan(f, from, len - from, out var end);
            chat.seen = end;
            var lines = new List<Line>(); string where = null;
            foreach (var raw in text.Split('\n'))
            {
                if (!raw.StartsWith("{") || !(raw.Contains("\"type\":\"user\"") || raw.Contains("\"type\":\"assistant\""))) continue;
                JObject o; try { o = JObject.Parse(raw); } catch { continue; }
                var type = (string)o["type"]; var ep = (string)o["entrypoint"] ?? "";
                if (type is not ("user" or "assistant") || (bool?)o["isSidechain"] == true || ep == "sdk-cli") continue;
                if ((string)o["message"]?["model"] == "<synthetic>") continue;   // Claude Code's own stand-in lines (a message held back by the check, "No response requested")
                var content = o["message"]?["content"];
                if (type == "user")
                {
                    // the Claude app puts its own <system-reminder> block before the person's words: only the words count
                    var said = content?.Type == JTokenType.String ? (string)content
                        : string.Join("\n", (content as JArray ?? new JArray()).Where(b => (string)b["type"] == "text"
                            && !((string)b["text"] ?? "").TrimStart().StartsWith("<system-reminder>")).Select(b => (string)b["text"]));
                    if ((bool?)o["isMeta"] == true)
                    {   // a message another Claude session sent: its text; anything else meta (reminders, caveats) isn't the person's
                        var m = Regex.Match(said ?? "", @"<cross-session-message[^>]*>\s*([\s\S]*?)\s*</cross-session-message>");
                        if (!m.Success) continue;
                        said = m.Groups[1].Value;
                    }
                    else if (string.IsNullOrWhiteSpace(said) || said.TrimStart().StartsWith("<")) continue;   // tool results, local commands' output
                    lines.Add(new Line { kind = Kind.Me, text = said.Trim(), midRun = true });
                }
                else foreach (var b in content as JArray ?? new JArray())
                {
                    if ((string)b["type"] == "text" && ((string)b["text"])?.Trim().Length > 0) lines.Add(new Line { kind = Kind.Ai, text = ((string)b["text"]).Trim() });
                    else if ((string)b["type"] == "tool_use")
                    {
                        var inp = b["input"] as JObject;
                        var what = (string)inp?["description"] ?? (string)inp?["command"] ?? (string)inp?["file_path"] ?? (string)inp?["pattern"] ?? (string)inp?["url"] ?? "";
                        lines.Add(new Line { kind = Kind.Step, tool = (string)b["name"], text = ((string)b["name"] + (what.Length > 0 ? ": " + Short(what.Split('\n')[0], 120) : "")) });
                    }
                }
                where ??= Where(ep);
            }
            if (lines.Count > 300) lines = lines.Skip(lines.Count - 300).ToList();
            if (lines.Count > 0)
            {
                Add(chat, Kind.Done, "In " + where + ":");
                var at = DateTime.Now;
                foreach (var l in lines) { l.at = at.ToString("HH:mm"); l.ticks = at.Ticks; chat.lines.Add(l); }
                if (chat.lines.Count > 600) Trim(chat);
                Changed?.Invoke();
            }
            Save(chat);
            return lines.Count(l => l.kind == Kind.Me);
        }

        /// Before FlexLab AI goes on with a chat's conversation: what happened to it outside comes in (the chat opened or looked
        /// at again). With `send` (a message goes now), other sides also let go. Returns why it must wait (it is working in the
        /// Claude app or a terminal now), or null.
        public static string TakeBack(Chat chat, bool send = false)
        {
            try { return TakeBackNow(chat, send); }
            catch (Exception e) { Debug.LogWarning("[flexlab] the Claude app's turns: " + e.Message); return null; }
        }
        static string TakeBackNow(Chat chat, bool send)
        {
            if (chat == null || string.IsNullOrEmpty(chat.session) || BusyIn(chat)) return null;
            if (send && MoveHere(chat)) return null;
            var f = TranscriptOf(chat.session); if (f == null) return null;
            var others = HoldersOf(chat.session).Where(h => !Ours(h)).ToList();
            if (others.FirstOrDefault(h => h.status != "idle") is Holder busy) return "Busy in " + Where(busy.entrypoint);
            int turns = CatchUp(chat, f);
            // a process that had it open remembers only its own turns (FlexLab AI's idle one, the Claude app's): they go, and the
            // conversation goes on from its true last turn
            if (turns > 0 || send && others.Any(h => h.entrypoint == "claude-desktop"))
            {
                if (RunOf(chat) is Run run) { Kill(run); Forget(run); SaveRuns(); }
                Settle(chat.session, f);
                chat.seen = Length(f); Save(chat);
            }
            return null;
        }

        // a message written while the conversation works in the Claude app: it waits (a "queued" line in the chat), then goes.
        // Which lines wait is kept in a file: a script reload or a Unity restart doesn't lose them.
        static string HeldFile => Path.Combine(Dir, "held-for-app.txt");
        static Dictionary<string, long> LoadHeld()
        {
            var d = new Dictionary<string, long>();
            try { if (File.Exists(HeldFile)) foreach (var row in File.ReadAllLines(HeldFile)) { var p = row.Split(' '); if (p.Length == 2 && long.TryParse(p[1], out var t)) d[p[0]] = t; } } catch { }
            return d;
        }
        static void SaveHeld(Dictionary<string, long> d)
        {
            try { if (d.Count == 0) File.Delete(HeldFile); else { Directory.CreateDirectory(Dir); File.WriteAllLines(HeldFile, d.Select(kv => kv.Key + " " + kv.Value)); } } catch { }
        }
        static Dictionary<string, long> held;
        static Dictionary<string, long> Held => held ??= LoadHeld();
        static Line HeldLine(Chat c, long ticks) => c?.lines.FirstOrDefault(l => l.kind == Kind.Me && l.queued && l.ticks == ticks);
        static double nextHeldCheck;
        /// Holds the message if the conversation is busy elsewhere (true: held).
        static bool HoldIfBusy(Chat chat, string text, List<string> files)
        {
            if (Held.TryGetValue(chat.id, out var t) && HeldLine(chat, t) is Line waiting)
            {   // one more while it waits: added to the waiting message
                waiting.text = (waiting.text + "\n" + text).Trim(); waiting.files.AddRange(files.Where(f => !waiting.files.Contains(f)));
                Save(chat); Changed?.Invoke(); return true;
            }
            var why = TakeBack(chat, send: true);
            if (why == null) return false;
            var line = Add(chat, Kind.Me, text, files, queued: true);
            Add(chat, Kind.Done, why + ": your message goes when it's done");
            Held[chat.id] = line.ticks; SaveHeld(Held);
            return true;
        }
        static void CheckHeld()
        {
            if (Held.Count == 0 || EditorApplication.timeSinceStartup < nextHeldCheck) return;
            nextHeldCheck = EditorApplication.timeSinceStartup + 1;
            foreach (var (id, ticks) in Held.ToList())
            {
                All.TryGetValue(id, out var chat);
                var line = HeldLine(chat, ticks);
                if (line == null) { Held.Remove(id); SaveHeld(Held); continue; }
                if (HoldersOf(chat.session).Any(x => !Ours(x) && x.status != "idle")) continue;
                Held.Remove(id); SaveHeld(Held);
                chat.lines.Remove(line);
                Ask(chat, line.text, line.files);
            }
        }

        /// "Open in the Claude app": this chat's conversation goes on in the Claude desktop app (Code tab), in this project's
        /// folder, under this chat's title. FlexLab AI lets it go first; what is said there shows here when the chat is used again.
        public static string OpenInClaudeApp(Chat chat)
        {
            if (chat == null || string.IsNullOrEmpty(chat.session)) return "Nothing to open yet: send this chat a message first.";
            if (BusyIn(chat)) return "FlexLab AI is working in this chat: wait for it, or Stop it, then open it in the Claude app.";
            MoveHere(chat);
            var f = TranscriptOf(chat.session);
            if (f == null) return "Claude Code's record of this conversation isn't on this computer.";
            if (RunOf(chat) is Run run) { Kill(run); Forget(run); SaveRuns(); }
            if (!HoldersOf(chat.session).Any(h => !Ours(h) && h.status != "idle")) Settle(chat.session, f);
            WriteTitle(chat);
            chat.seen = Length(f);
            Add(chat, Kind.Done, "Opened in the Claude app: what's said there shows here");
            Application.OpenURL("claude://resume?session=" + chat.session);
            return null;
        }

        /// After FlexLab AI's own turn: a Claude app process that had the conversation open meanwhile (opened during the turn)
        /// knows only part of it; it goes (the app starts it again from the transcript at its next message).
        static void AfterOwnTurn(Chat chat)
        {
            if (chat == null || string.IsNullOrEmpty(chat.session) || TranscriptOf(chat.session) is not string f) return;
            chat.seen = Length(f);   // its own turns: not news when the chat is opened again
            // the app's idle window lets go: its next message starts from this turn
            if (!appWaiting.Contains(chat.session))   // not while its message waits on the check: it goes in that process now
                foreach (var h in HoldersOf(chat.session).Where(h => h.entrypoint == "claude-desktop" && h.status == "idle")) try { Process.GetProcessById(h.pid).Kill(); } catch { }
            // and the conversation's "go on from here" mark points at this turn: our own process writes it only at its next message or exit,
            // and a message held back by the check meanwhile (from the app or a terminal) leaves a mark at its own place, before this answer
            MarkLast(f, chat.session);
            chat.seen = Length(f);
        }

        /// The Claude app or a terminal is about to send a message in a conversation (their UserPromptSubmit hook asks FlexLab,
        /// FlexConnect.WriteAppGuard): why it must not now, or null. While FlexLab AI works on it, a message from there would
        /// split the conversation in two; a window that loaded it before FlexLab AI's last turn doesn't know that turn.
        // FlexLab AI's own runs work in this folder too, so the same check in .claude/settings.local.json sees their messages:
        // what was just sent to a run goes through (once). Fingerprints, in SessionState: a script reload in between doesn't lose them.
        const string OwnKey = "FlexLab.Live.OwnPrompts";
        static string PromptPrint(string s)
        {
            using var sha = System.Security.Cryptography.SHA1.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes((s ?? "").Replace("\r\n", "\n").Trim()))).Replace("-", "").Substring(0, 16);
        }
        static void SentOwn(string text)
        {
            long now = DateTime.UtcNow.Ticks;
            var kept = SessionState.GetString(OwnKey, "").Split('\n').Where(l => l.Length > 17 && long.TryParse(l.Substring(17), out var at) && now - at < TimeSpan.TicksPerMinute * 10);
            SessionState.SetString(OwnKey, string.Join("\n", kept.Append(PromptPrint(text) + " " + now)));
        }
        static bool OwnPrompt(string prompt)
        {
            var print = PromptPrint(prompt) + " ";
            var lines = SessionState.GetString(OwnKey, "").Split('\n').ToList();
            int i = lines.FindIndex(l => l.StartsWith(print));
            if (i < 0) return false;
            lines.RemoveAt(i); SessionState.SetString(OwnKey, string.Join("\n", lines));
            return true;
        }

        // A message from the Claude app or a terminal in a conversation FlexLab AI has (the UserPromptSubmit check, FlexConnect.WriteAppGuard):
        // nothing is refused. While FlexLab AI answers, the message waits and goes when it finishes (AgentMcp's hook holds it);
        // then it goes with what FlexLab AI said since that window loaded the conversation, which the window doesn't know (Meanwhile).
        static readonly HashSet<string> appWaiting = new();
        static Chat ChatOf(string session) => string.IsNullOrEmpty(session) ? null : All.Values.FirstOrDefault(c => c.session == session);

        /// "own": FlexLab AI's own message to its run; "busy": FlexLab AI answers in this conversation now (the message waits); "go".
        public static string PromptState(string session, string prompt)
        {
            if (OwnPrompt(prompt)) return "own";
            if (ChatOf(session) is not Chat chat || !BusyIn(chat)) return "go";
            appWaiting.Add(session);   // its window waits on this check: FlexLab AI's turn end must not stop that process (AfterOwnTurn)
            return "busy";
        }
        public static bool BusyIn(string session) => ChatOf(session) is Chat chat && BusyIn(chat);
        public static void DoneWaiting(string session) => appWaiting.Remove(session);

        /// What FlexLab AI said in this conversation since the window sending now loaded it (its process's start), from the transcript:
        /// each request and answer, the newest kept when it's long. Null when that window knows it all.
        public static string Meanwhile(string session)
        {
            if (ChatOf(session) == null || TranscriptOf(session) is not string f) return null;
            var others = HoldersOf(session).Where(h => !Ours(h) && h.startedAt > 0).ToList();
            if (others.Count == 0) return null;
            var since = DateTimeOffset.FromUnixTimeMilliseconds(others.Min(h => h.startedAt)).UtcDateTime;
            var said = new List<string>();
            foreach (var raw in File.ReadLines(f))
            {
                if (!raw.Contains("\"sdk-cli\"") || !(raw.Contains("\"type\":\"user\"") || raw.Contains("\"type\":\"assistant\""))) continue;
                JObject o; try { o = JObject.Parse(raw); } catch { continue; }
                if ((string)o["entrypoint"] != "sdk-cli" || (bool?)o["isSidechain"] == true || (bool?)o["isMeta"] == true) continue;
                if (!DateTime.TryParse((string)o["timestamp"], null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at) || at <= since) continue;
                var content = o["message"]?["content"];
                var text = content?.Type == JTokenType.String ? (string)content
                    : string.Join("\n", (content as JArray ?? new JArray()).Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]));
                if (string.IsNullOrWhiteSpace(text) || (string)o["message"]?["model"] == "<synthetic>") continue;
                if ((string)o["type"] == "user")
                {
                    int r = text.LastIndexOf("Request: ", StringComparison.Ordinal);   // FlexLab's earlier format: its context, then the request
                    said.Add("The person (in Unity): " + (r >= 0 ? text.Substring(r + 9) : text).Trim());
                }
                else said.Add("FlexLab AI: " + text.Trim());
            }
            if (said.Count == 0) return null;
            var all = string.Join("\n\n", said);
            if (all.Length > 8000) all = "…" + all.Substring(all.Length - 8000);
            return "While this window had the conversation open, it went on in Unity's FlexLab AI chat (the same conversation; you didn't see these turns). " +
                "Take them as said before the message above:\n\n" + all;
        }

        // ── conversations started in the Claude app or a terminal for this project, opened as FlexLab AI chats ──
        public class Outside { public string session, title, where; public DateTime at; }
        public static List<Outside> OutsideConversations(int max = 25)
        {
            var list = new List<Outside>();
            var dir = OwnTranscripts; if (!Directory.Exists(dir)) return list;
            var mine = All.Values.Select(c => c.session).Where(s => s != null).ToHashSet();
            foreach (var fi in new DirectoryInfo(dir).GetFiles("*.jsonl").OrderByDescending(x => x.LastWriteTimeUtc).Take(200))
            {
                var id = Path.GetFileNameWithoutExtension(fi.Name);
                if (mine.Contains(id) || fi.Length < 2000) continue;
                string ep = null, first = null;
                foreach (var raw in ReadSpan(fi.FullName, 0, 512 << 10, out _).Split('\n'))
                {
                    if (!raw.Contains("\"type\":\"user\"")) continue;
                    JObject o; try { o = JObject.Parse(raw); } catch { continue; }
                    if ((string)o["type"] != "user" || (bool?)o["isSidechain"] == true || (bool?)o["isMeta"] == true) continue;
                    ep ??= (string)o["entrypoint"];
                    var c = o["message"]?["content"];
                    var t = c?.Type == JTokenType.String ? (string)c : string.Join(" ", (c as JArray ?? new JArray()).Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]));
                    if (!string.IsNullOrWhiteSpace(t) && !t.TrimStart().StartsWith("<")) { first = t; break; }
                }
                if (ep == null || ep == "sdk-cli" || first == null) continue;   // FlexLab AI's own runs, helpers, empty ones
                string title = null;
                foreach (var raw in ReadSpan(fi.FullName, Math.Max(0, fi.Length - (256 << 10)), 256 << 10, out _).Split('\n').Reverse())
                {
                    var m = Regex.Match(raw, "\"(?:customTitle|aiTitle)\":(\"(?:[^\"\\\\]|\\\\.)*\")");
                    if (m.Success) { try { title = JToken.Parse(m.Groups[1].Value).ToString(); } catch { } break; }
                }
                title ??= first.Split('\n')[0].Trim();
                list.Add(new Outside { session = id, title = Short(title, 60), where = Where(ep), at = fi.LastWriteTime });
                if (list.Count >= max) break;
            }
            return list;
        }

        /// A conversation of the Claude app or a terminal as a FlexLab AI chat: its last turns show, and it goes on here.
        public static Chat OpenOutside(Outside o)
        {
            var have = All.Values.FirstOrDefault(c => c.session == o.session);
            if (have != null) { Open(have); return have; }
            var chat = Create(); chat.session = o.session; chat.title = o.title;
            var f = TranscriptOf(o.session);
            if (f != null) CatchUp(chat, f, Math.Max(0, Length(f) - (8L << 20)));
            if (chat.Empty) Add(chat, Kind.Done, "Conversation from " + o.where + " — go on here.");
            Save(chat); Open(chat);
            return chat;
        }
    }
}
