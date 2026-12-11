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
    public static partial class LiveAgent
    {
        public enum Kind { Me, Ai, Step, Error, Done, Plan, Check, Files }   // Check: a check in the game — what it measured and its picture; Files: what a request changed
        [Serializable] public class Line { public Kind kind; public string text; public string at; public List<string> files = new(); public bool queued; public string checkpoint; public long ticks; public bool midRun;
            // a message on its way: "sending" (shown at once, handed to the agent right after the window shows it), "failed" (not
            // handed over or refused at once: sendWhy says why; Resend or Edit). Both are `queued` too, so nothing takes them for a request.
            public string send, sendWhy;
            public string ask;   // a message sent from FlexLab AI's own page: the id of its ask, so the page knows it arrived (and it is never taken twice)
            // a step's detail, like Claude Code's: the tool, its call id, what it was given (command, edit, check code) and what came back
            public string tool, toolId, detail, result; public bool failed;
            public List<string> proof = new();   // a task list: "task\u0001what proved it" for each task finished
            public List<string> took = new();    // a task list: "task\u0001seconds it took" for each task finished
        }
        [Serializable] public class Chat
        {
            public string id, title, session, facts; public long updated; public List<Line> lines = new(); public bool archived;   // facts: project facts sent last — a resumed chat gets only what changed
            public long seen;         // how much of the conversation's transcript (bytes) this chat has taken in: more is what the Claude app or a terminal added (LiveAgentClaudeApp)
            public int ctx, ctxMax;   // how full the conversation's context is (tokens of the last turn / the model's window)
            public long doneAt;       // when its last request finished (ticks): a big chat idle past the prompt cache gets a "Compact" hint
            public bool fork;         // a fork of another chat: its first request goes on from that conversation as a new one (--fork-session)
            public string parent;     // id of the chat this one was forked from (the list shows it as a branch under that chat); null: top-level
            public string branch;     // the git branch it was started on: the list shows the current branch's chats (null: no git, shows everywhere)
            public bool sub, owes;    // sub: opened by the main chat `parent` for one task of a big list (OpenChats); owes: it still owes the main a report
            public bool Empty => lines.Count == 0;
            public string Title => string.IsNullOrWhiteSpace(title) ? "New chat" : title;
        }

        static readonly string Dir = Path.Combine("Library", "FlexLabLive", "agent");
        static string ChatsDir => Path.Combine(Dir, "chats");
        static string CurrentFile => Path.Combine(Dir, "current.txt");
        static Dictionary<string, Chat> all; static Chat current;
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
        /// The tasks of this request's list that aren't marked done ("a; b"), or null (no list, or all done). Main thread.
        // tool calls since a chat's agent last sent its task list: a list left behind mid-work gets one nudge every PlanNudgeSteps calls
        static readonly Dictionary<string, int> planSteps = new();
        // what each task's time and proof count from; kept over script reloads (entering Play reloads them mid-task, and a task
        // whose start was lost read "not checked" though its checks ran)
        class TaskMarks { public Dictionary<string, long> taskStart = new(), lastDone = new(); public Dictionary<string, int> planMark = new(), taskLine = new(); }
        static TaskMarks marks;
        static TaskMarks Marks => marks ??= LoadMarks();
        static TaskMarks LoadMarks() { try { return Newtonsoft.Json.JsonConvert.DeserializeObject<TaskMarks>(SessionState.GetString("FlexLab.Live.TaskMarks", "")) ?? new TaskMarks(); } catch { return new TaskMarks(); } }
        static void SaveMarks() => SessionState.SetString("FlexLab.Live.TaskMarks", Newtonsoft.Json.JsonConvert.SerializeObject(Marks));
        static Dictionary<string, long> taskStart => Marks.taskStart;   // chat + task → when it went in progress (ticks)
        static Dictionary<string, long> lastDone => Marks.lastDone;     // chat → when its last task finished (ticks)
        static Dictionary<string, int> planMark => Marks.planMark;      // chat → its line count when the task list last changed
        static Dictionary<string, int> taskLine => Marks.taskLine;      // chat + task → the chat's line count when it went in progress

        /// What proved a task finished: the checks and reads that came back fine since the task list last changed; null: none.
        static string ProofSince(Chat chat, int from, string task = null)
        {
            var all = chat.lines.Skip(Math.Max(0, from)).Where(x => x.kind == Kind.Step && !x.failed && x.result != null).ToList();
            // a commit task is proved by its commit ("[main 3236673] …"), not by game runs that happened meanwhile
            var commit = all.Where(x => x.tool == "Bash" || x.tool?.StartsWith("mcp__flexlab__") == true)
                .Select(x => Regex.Match(x.result, @"^\[[^\]\s]+(?: \([^)]*\))? ([0-9a-f]{7,})\]", RegexOptions.Multiline)).LastOrDefault(m => m.Success);
            var steps = all.Where(x => x.tool is "mcp__flexlab__run" or "mcp__flexlab__pausepoint").ToList();
            if (commit != null && (steps.Count == 0 || task != null && Regex.IsMatch(task, @"(?i)commit|коммит"))) return "committed " + commit.Groups[1].Value;
            if (steps.Count == 0) return null;
            var checks = steps.Select(x => Regex.Match(x.result, @"Checks: (\d+)/(\d+) pass")).Where(m => m.Success).LastOrDefault();
            if (checks != null) return checks.Groups[1].Value == checks.Groups[2].Value ? $"checks {checks.Groups[1].Value}/{checks.Groups[2].Value} pass"
                : $"checks {checks.Groups[1].Value}/{checks.Groups[2].Value} pass — {int.Parse(checks.Groups[2].Value) - int.Parse(checks.Groups[1].Value)} failing";
            var tests = steps.Select(x => Regex.Match(x.result, @"(\d+) passed")).Where(m => m.Success).LastOrDefault();
            if (tests != null) return $"tests: {tests.Groups[1].Value} passed";
            if (steps.Any(x => x.tool == "mcp__flexlab__run" && Regex.IsMatch(x.detail ?? "", @"yield return|Hot\.(Expect|Until|Step|Hold|Press)"))) return "ran in the game";
            if (steps.Any(x => x.tool == "mcp__flexlab__run")) return "read back";
            return null;
        }
        const int PlanNudgeSteps = 12, NoPlanNudgeSteps = 2;
        /// For the hook after a tool: a reminder when the task list above the chat still shows an old step while the agent works on.
        public static string TasksNudge(string session)
        {
            var chat = All.Values.FirstOrDefault(c => c.session == session && Runs.ContainsKey(c.id));
            if (chat == null) return null;
            var lastMe = chat.lines.FindLastIndex(x => x.kind == Kind.Me && !x.queued && !x.midRun);
            var plan = chat.lines.FindLastIndex(x => x.kind == Kind.Plan);
            if (plan < lastMe)
            {   // no task list for this request yet, though it's already editing: one reminder per request
                // changing steps only (a question answered by reading never gets this), at most once per request (kept over script reloads)
                int steps = chat.lines.Skip(lastMe + 1).Count(x => x.kind == Kind.Step && x.tool is "Edit" or "Write" or "NotebookEdit" or "mcp__flexlab__run");
                var nkey = "FlexLab.Live.NoPlanNudged." + chat.id;
                if (steps < NoPlanNudgeSteps || SessionState.GetInt(nkey, -1) == lastMe) return null;
                SessionState.SetInt(nkey, lastMe);
                return "FlexLab: this request has no task list yet. If it is more than a question or one tiny edit, call " +
                       "mcp__flexlab__tasks now with every thing asked, the current one in_progress, then go on — no words about it. If it really is one small thing, ignore this.";
            }
            if (!planSteps.TryGetValue(chat.id, out var n) || n < PlanNudgeSteps) return null;
            var rows = chat.lines[plan].text.Split('\n');
            if (!rows.Any(r => r.StartsWith("pending|") || r.StartsWith("in_progress|"))) return null;
            planSteps[chat.id] = 0;
            var cur = rows.FirstOrDefault(r => r.StartsWith("in_progress|"))?.Substring(12);
            return $"FlexLab: {n} tool calls since you last sent your task list; above the chat it still shows " + (cur != null ? $"“{cur}” in progress" : "nothing in progress") +
                ". If you finished or moved on, call mcp__flexlab__tasks now with the whole list as it really is (completed / in_progress), then go on — no words about it.";
        }

        /// What the person added mid-run after the task list was last sent (or with no list at all): an ask that may not be in the list.
        public static string MidRunUnlisted(string session)
        {
            var chat = All.Values.FirstOrDefault(c => c.session == session);
            if (chat == null) return null;
            int me = chat.lines.FindLastIndex(x => x.kind == Kind.Me && !x.queued && !x.midRun);
            int plan = chat.lines.FindLastIndex(x => x.kind == Kind.Plan);
            int from = plan > me ? Math.Max(plan, planMark.TryGetValue(chat.id, out var pm) ? pm : 0) : me + 1;
            var added = chat.lines.Skip(Math.Max(0, from)).Where(x => x.kind == Kind.Me && x.midRun && !string.IsNullOrWhiteSpace(x.text)).Select(x => "“" + x.text.Trim() + "”").ToList();
            return added.Count == 0 ? null : string.Join("; ", added);
        }

        public static string UnfinishedTasks(string session)
        {
            var chat = All.Values.FirstOrDefault(c => c.session == session);
            if (chat == null) return null;
            var lastMe = chat.lines.FindLastIndex(x => x.kind == Kind.Me && !x.queued && !x.midRun);
            var plan = chat.lines.FindLastIndex(x => x.kind == Kind.Plan);
            if (plan <= lastMe) return null;
            var left = chat.lines[plan].text.Split('\n').Where(x => x.Length > 0 && !x.StartsWith("completed|")).Select(x => x.Substring(x.IndexOf('|') + 1)).ToList();
            return left.Count == 0 ? null : string.Join("; ", left);
        }

        public static bool FullAccess => Access == "bypass" || Access == "auto";
        /// Permission mode, as in the Claude app (Claude Code --permission-mode). Auto: Claude Code's own check lets safe steps go
        /// and asks on a card only before a risky one. Manual: a card before every change. Accept edits: file edits go, commands
        /// and other programs ask. Plan: reads and plans, a card starts the work. Bypass permissions: anything, never asks.
        public static readonly string[] Accesses = { "auto", "manual", "edits", "plan", "bypass" };
        public static readonly string[] AccessTitles = { "Auto", "Manual", "Accept edits", "Plan", "Bypass permissions" };
        public static readonly string[] AccessTips =
        {
            "Claude decides",
            "Asks before changes",
            "Edits without asking",
            "Plans first",
            "Never asks",
        };
        public static string Access
        {
            get
            {
                var v = EditorPrefs.GetString("FlexLab.Live.AgentAccess", "");
                if (v == "ask") return "edits"; if (v == "full") return "bypass";   // names of 0.6.42
                if (Array.IndexOf(Accesses, v) >= 0) return v;
                return EditorPrefs.HasKey("FlexLab.Live.AgentFull") && !EditorPrefs.GetBool("FlexLab.Live.AgentFull", true) ? "edits" : "auto";   // the old on/off switch
            }
            set => EditorPrefs.SetString("FlexLab.Live.AgentAccess", value);
        }

        // Each chat has its own Claude Code process, and several chats can work at once. The process stays while the chat is in use:
        // the next request and anything written while it works go straight into it (stream-json on its input), with no restart.
        // Run state lives in SessionState (survives script reloads): process, its input and output files, how much was read.
        [Serializable] class Run
        {
            public string chat, inFile, outFile, now, setup, lastRaw; public bool lostSession;
            public int pid, readPos;
            public long pidStart;   // the process's start time (UTC ticks): a pid alone may be another program's after a reboot
            public float startedAt, idleSince;
            public bool working, gotResult, answeredEarly;
            // with hooks the request ends when FlexLab's Stop hook lets it, not at the answer: the hook may send it on (tasks left,
            // the project broken), and "done", the files and the Play must not be given up before that
            public bool hooks, endSeen, stopPassed;   // hooks: its process was started with FlexLab's hooks
            public bool clean;   // started without Unity's handles (0.6.81 on): Windows replaces one that isn't (see LoadRuns)
            public int helpers;   // background helpers still at work: the request isn't done until they are and the agent has put it together
            public float stopping;   // Stop asked it to interrupt (when): the process stays for the next request
            public int thinkTok;     // thinking tokens of the current step so far (shown while it thinks)
            public int outTok, msgTok;   // tokens written in this request: finished messages, and the message being written
            [Newtonsoft.Json.JsonIgnore] public string partial;   // the text being written now (streamed), shown until its message comes whole
        }
        static Dictionary<string, Run> runs;
        static Dictionary<string, Run> Runs => runs ??= LoadRuns();
        // kept in this Unity session (script reloads) and on disk: after Unity is restarted (it hung, it crashed) the chats go on
        static string RunsFile => Path.Combine(Dir, "runs.json");
        static void SaveRuns()
        {
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(Runs.Values.ToList());
            SessionState.SetString("FlexLab.Live.AgentRuns", json);
            try { Directory.CreateDirectory(Dir); File.WriteAllText(RunsFile, json); } catch { }
        }
        static Dictionary<string, Run> LoadRuns()
        {
            var json = SessionState.GetString("FlexLab.Live.AgentRuns", "");
            bool fresh = json.Length == 0;   // a new Unity: what the last one left on disk
            if (fresh) try { json = File.Exists(RunsFile) ? File.ReadAllText(RunsFile) : "[]"; } catch { json = "[]"; }
            List<Run> list; try { list = Newtonsoft.Json.JsonConvert.DeserializeObject<List<Run>>(json) ?? new List<Run>(); } catch { list = new List<Run>(); }
            var d = list.Where(r => r.chat != null).GroupBy(r => r.chat).ToDictionary(g => g.Key, g => g.First());
            bool win = Application.platform == RuntimePlatform.WindowsEditor, dropped = false;
            if (d.Count > 0)
            {   // the clock starts again with Unity; a request whose agent is gone with the old Unity goes on in a new one
                float now = (float)EditorApplication.timeSinceStartup;
                foreach (var r in d.Values.ToList())
                {
                    // Windows: a chat process an older FlexLab started holds copies of Unity's handles, the game's sockets too
                    // ("port in use" on the next Play): it's ended here, its request goes on in a clean one (--resume)
                    bool old = win && !r.clean && r.pid > 0;
                    if (old) { KillTree(r.pid); r.pid = 0; }
                    if (!fresh && !old) continue;
                    if (fresh) { r.startedAt = r.idleSince = now; r.stopping = 0; }
                    // from an earlier Unity: the chat's own shell, not a stranger that got its number after a reboot (it'd be killed later)
                    if (fresh ? r.pid != 0 && Ours(r.pid, r.pidStart, "cmd", "sh") : Alive(r)) continue;
                    d.Remove(r.chat); dropped = true;
                    var why = old ? "FlexLab was updated and restarted your process while you worked on this."
                                  : "Unity stopped and was opened again while you worked on this.";
                    if (r.working) EditorApplication.delayCall += () =>
                    {
                        if (All.TryGetValue(r.chat, out var c) && !BusyIn(c))
                            Ask(c, why + " Go on from where you stopped: check what is already done before redoing it.");
                    };
                }
            }
            if (dropped) EditorApplication.delayCall += SaveRuns;   // not noted again by the next script reload
            return d;
        }
        static Run RunOf(Chat c) => c != null && Runs.TryGetValue(c.id, out var r) ? r : null;

        /// Some chat's agent is working (FlexLab Live and the editor keep-awake use this).
        public static bool Busy => Runs.Values.Any(r => r.working);
        public static bool BusyIn(Chat c) => RunOf(c)?.working == true;
        /// The open chat if its agent works, else another chat that works.
        public static Chat RunChat => BusyIn(Current) ? Current : Runs.Values.Where(r => r.working).Select(r => All.TryGetValue(r.chat, out var c) ? c : null).FirstOrDefault(c => c != null);
        /// What the agent is doing now ("edits Dash.cs") — of the open chat if it works, else of a chat that works.
        public static string Now => (BusyIn(Current) ? RunOf(Current) : Runs.Values.FirstOrDefault(r => r.working))?.now;
        /// How long the open chat's current work takes: "42 s", "2:05".
        public static string Elapsed => ElapsedIn(Current);
        public static string ElapsedIn(Chat c) { var r = RunOf(c); var t = r == null ? 0 : (int)(EditorApplication.timeSinceStartup - r.startedAt); return t < 60 ? t + " s" : $"{t / 60}:{t % 60:00}"; }
        /// What this chat's agent is doing now (null: it doesn't work).
        public static string NowIn(Chat c) => BusyIn(c) ? RunOf(c).now : null;
        /// The text this chat's agent is writing right now (as it streams), or null.
        public static string PartialIn(Chat c) => BusyIn(c) ? RunOf(c).partial : null;
        /// Tokens this chat's agent wrote in the current request so far.
        public static int TokensIn(Chat c) { var r = RunOf(c); return r == null || !r.working ? 0 : r.outTok + r.msgTok; }

        static LiveAgent()
        {
            EditorApplication.update += Tick; EditorApplication.quitting += StopAll;
            Application.logMessageReceivedThreaded += (text, stack, type) =>
            {   // the latest Console error: the agent window offers "Fix this" (one click → a request with the error and its stack)
                if (type != LogType.Error && type != LogType.Exception) return;
                if (text == null || text.StartsWith("[live]") || text.StartsWith("[flexlab") || text.StartsWith("[hot]")) return;
                // only errors the project's own code can fix: Unity's internal editor errors ("Invalid editor window …", layout,
                // importer noise) name no project file, and "Fix this" on them only wastes a request
                if (!(text.Contains("Assets/") || text.Contains("Assets\\") || (stack ?? "").Contains("Assets/"))) return;
                LastErrorStack = stack ?? ""; LastError = text;
            };
        }
        public static volatile string LastError, LastErrorStack;

        /// A short line in the open chat (e.g. what a revert did).
        public static void Say(string text) { Add(Current, Kind.Done, text); }
        public static void Say(Chat chat, string text) { Add(chat ?? Current, Kind.Done, text); }

        /// One file of a request's changed-files card back to how it was before the request (scenes and prefabs: outside Play).
        public static string RevertFile(Line card, string path)
        {
            if (EditorApplication.isPlaying && Regex.IsMatch(path, @"\.(unity|prefab)$")) return "leave Play first to put a scene or prefab back";
            if (!Autosave.RestoreFile(card.checkpoint, path)) return "couldn't restore " + Path.GetFileName(path);
            card.text = string.Join("\n", card.text.Split('\n').Select(r => r.EndsWith("\t" + path) ? "↶\t" + path : r));
            if (Current != null) Save(Current);
            AssetDatabase.Refresh();
            Changed?.Invoke();
            return "put back: " + Path.GetFileName(path);
        }

        /// What a file of a request's card looked like before and now, as a diff file opened in the default app.
        public static void ShowDiff(Line card, string path)
        {
            var root = Autosave.Root; if (root.Length == 0) return;
            var full = Path.Combine(root, path);
            var diff = Autosave.Git(root, null, $"diff --no-color {card.checkpoint} -- \"{path}\"").outp;
            if (string.IsNullOrWhiteSpace(diff) && File.Exists(full)) { EditorUtility.OpenWithDefaultApp(full); return; }   // a new file: the file itself
            var f = Path.GetFullPath(Path.Combine(Dir, "diff-" + Path.GetFileName(path) + ".diff"));
            File.WriteAllText(f, diff); EditorUtility.OpenWithDefaultApp(f);
        }

        // ── compacting a big chat: only when the person clicks (a summary replaces the old turns — what matters must survive it) ──
        public const int CompactAbove = 150000;
        /// A big chat that sat idle past the prompt cache (5 min): its next request would read it all again at full price on every step.
        public static bool CompactWorth(Chat c) => c != null && !string.IsNullOrEmpty(c.session) && c.ctx >= CompactAbove && !BusyIn(c)
            && c.doneAt > 0 && (DateTime.Now - new DateTime(c.doneAt)).TotalMinutes >= 5;
        /// Claude Code's own /compact, told what to keep.
        public static void Compact(Chat c)
        {
            if (c == null || string.IsNullOrEmpty(c.session) || BusyIn(c)) return;
            Add(c, Kind.Step, $"compacts the conversation ({c.ctx / 1000}K tokens)");
            Start(c, "/compact Keep everything needed to go on: the person's requests and what they asked to change, decisions made and why, " +
                "every file and scene object changed (paths), how each was checked and what the checks showed, what is still open or broken, " +
                "the project's rules learned here. Drop tool output, file dumps and dead ends.", new List<string>(), true);
        }

        /// "Fix this" on a Console error.
        public static void FixError(string text, string stack, Chat chat = null)
        {
            var st = string.Join("\n", (stack ?? "").Split('\n').Where(l => l.Trim().Length > 0).Take(8));
            Ask(chat ?? Current, "Fix this error from the Unity Console — find the cause, fix it, then check it's gone:\n" + text.Trim() + (st.Length > 0 ? "\n" + st : ""));
        }

        // ── is Claude Code installed ──
        static string claude;
        public static string ClaudePath => claude ??= ClaudeFind.Find() ?? "";
        public static string Problem => ClaudePath.Length == 0 ? "FlexLab AI didn't find Claude Code on this computer." : null;
        public static void Recheck() { claude = null; Changed?.Invoke(); }
        /// "Look again": the whole search again, the shells too, and its result to the Console.
        public static void LookAgain() { ClaudeFind.Again(); Recheck(); }
        /// Doesn't block the agent, but worth knowing: a variable is set that can make Claude Code bill the paid API instead of the subscription.
        /// Claude Code runs on the person's subscription only: the variables that would send it to a paid API key, another
        /// server or a cloud provider are not passed on to it.
        static void SubscriptionOnly(ProcessStartInfo psi)
        {
            foreach (var name in new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY" })
                psi.EnvironmentVariables.Remove(name);
            // Unity started from a Claude Code session (an agent opened it) carries that session's variables: FlexLab AI's runs
            // would pass for it (the Claude app's entry point, its child session, its message socket). They start clean.
            if (psi.EnvironmentVariables.ContainsKey("CLAUDECODE"))
                foreach (var name in psi.EnvironmentVariables.Keys.Cast<string>().Where(k => k != "CLAUDE_CONFIG_DIR" &&
                    (k == "CLAUDECODE" || k == "CLAUDE_PID" || k == "CLAUDE_EFFORT" || k.StartsWith("CLAUDE_CODE_") || k.StartsWith("CLAUDE_AGENT_SDK_") || k.StartsWith("CLAUDE_PREVIEW_"))).ToList())
                    psi.EnvironmentVariables.Remove(name);
            // a shell command's output (project docs read with one cat) is cut to a short preview past ~30 KB, and the agent
            // goes on without the rest; a person's own setting wins
            if (string.IsNullOrEmpty(psi.EnvironmentVariables["BASH_MAX_OUTPUT_LENGTH"])) psi.EnvironmentVariables["BASH_MAX_OUTPUT_LENGTH"] = "100000";
        }

        /// Claude Code's path (ClaudeFind: the chosen file, the usual installs, the Claude app, the editor extensions, the shells).
        public static string FindClaude() => ClaudeFind.Search(true).path;

        // ── model names and subscription limits ──
        // Both come free from Claude Code's own `/usage` command: no model turn, nothing spent. The start line of the run
        // names the real model behind the alias (opus → claude-opus-5-5), the answer lists the limits (5-hour, week).
        public class Limit { public string name; public int used; public string resets; }
        public static List<Limit> Limits { get; private set; } = LoadLimits();
        static List<Limit> LoadLimits() =>
            EditorPrefs.GetString("FlexLab.Live.LastLimits", "").Split('\n').Select(x => x.Split('\t')).Where(f => f.Length == 3 && int.TryParse(f[1], out _))
                .Select(f => new Limit { name = f[0], used = int.Parse(f[1]), resets = f[2].Length > 0 ? f[2] : null }).ToList();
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
                psi.EnvironmentVariables["DISABLE_AUTOUPDATER"] = "1"; SubscriptionOnly(psi);
                psi.EnvironmentVariables["PATH"] = ShellPath();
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
                psi.EnvironmentVariables["DISABLE_AUTOUPDATER"] = "1"; SubscriptionOnly(psi);
                psi.EnvironmentVariables["PATH"] = ShellPath();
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

        /// PATH for Claude Code and the tools: Claude Code's own folder first (an npm install finds its node next to it), then
        /// Unity's PATH and the usual folders (Unity started from the Hub/Finder has a short PATH); on Windows the current PATH
        /// from the registry too (Unity's can be older than an install).
        public static string ShellPath()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var own = string.IsNullOrEmpty(claude) ? null : Path.GetDirectoryName(claude);
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                string Reg(EnvironmentVariableTarget t) { try { return Environment.GetEnvironmentVariable("Path", t); } catch { return null; } }
                return string.Join(";", new[] { own, Environment.GetEnvironmentVariable("PATH"), Reg(EnvironmentVariableTarget.User), Reg(EnvironmentVariableTarget.Machine), Path.Combine(home, ".unity", "bin") }
                    .Where(x => !string.IsNullOrEmpty(x)).SelectMany(x => x.Split(';')).Select(x => Environment.ExpandEnvironmentVariables(x.Trim())).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
            }
            return (own != null ? own + ":" : "") + (Environment.GetEnvironmentVariable("PATH") ?? "") + ":/usr/bin:/bin:/usr/local/bin:/opt/homebrew/bin:" + Path.Combine(home, ".local/bin") + ":" + Path.Combine(home, ".unity/bin");
        }

        static void ApplyInfo()
        {
            if (infoRunning != 2) return;
            lock (infoLock)
            {
                if (gotLimits != null) { Limits = gotLimits; EditorPrefs.SetString("FlexLab.Live.LastLimits", string.Join("\n", Limits.Select(l => l.name + "\t" + l.used + "\t" + (l.resets ?? "")))); }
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
        internal static Chat ById(string id) => id != null && All.TryGetValue(id, out var c) ? c : null;
        static Dictionary<string, Chat> All { get { if (all == null) LoadAll(); return all; } }
        /// Chats for the list on the left, newest first; an empty chat shows only while it is the open one.
        public static List<Chat> Chats => All.Values.Where(c => !c.archived && OnBranch(c) && (!c.Empty || c == current)).OrderByDescending(c => c.updated).ToList();
        public static List<Chat> Archived => All.Values.Where(c => c.archived && OnBranch(c)).OrderByDescending(c => c.updated).ToList();
        /// Chats started on other git branches: out of the list, under "Other branches" at its bottom.
        public static List<Chat> OtherBranches => All.Values.Where(c => !c.archived && !c.Empty && !OnBranch(c)).OrderByDescending(c => c.updated).ToList();

        // ── chats per git branch: switching branches switches the chat list with it (other branches' chats stay on disk) ──
        public static bool OnBranch(Chat c) => string.IsNullOrEmpty(c.branch) || GitBranch == null || c.branch == GitBranch;
        static string gitBranch; static double branchAt = -10;
        /// The project's current git branch (read from .git/HEAD, at most every 2 s); null when the project isn't in git.
        public static string GitBranch
        {
            get
            {
                if (EditorApplication.timeSinceStartup - branchAt < 2) return gitBranch;
                branchAt = EditorApplication.timeSinceStartup;
                try
                {
                    for (var d = new DirectoryInfo(Directory.GetCurrentDirectory()); d != null; d = d.Parent)
                    {
                        var g = Path.Combine(d.FullName, ".git");
                        if (File.Exists(g))   // a worktree: ".git" names its git folder
                        {
                            var line = File.ReadAllText(g).Trim();
                            if (line.StartsWith("gitdir:")) { var gd = line.Substring(7).Trim(); g = Path.IsPathRooted(gd) ? gd : Path.Combine(d.FullName, gd); }
                        }
                        if (!Directory.Exists(g)) continue;
                        var head = File.ReadAllText(Path.Combine(g, "HEAD")).Trim();
                        return gitBranch = head.StartsWith("ref: refs/heads/") ? head.Substring(16) : "(no branch)";
                    }
                }
                catch { }
                return gitBranch = null;
            }
        }
        /// Chats from before chats had a branch: the branch the project was on when each was started, from git's own log of checkouts.
        static void TagOldChats()
        {
            var cur = GitBranch; if (cur == null) return;
            var old = all.Values.Where(c => c.branch == null).ToList(); if (old.Count == 0) return;
            var moves = new List<(long at, string from, string to)>();
            try
            {
                var log = Autosave.Git(Directory.GetCurrentDirectory(), null, "reflog show --date=unix --format=%gd%x09%gs HEAD").outp;
                foreach (var l in log.Split('\n'))
                {
                    var m = Regex.Match(l, @"\{(\d+)\}\tcheckout: moving from (.+) to (.+)$");
                    if (m.Success) moves.Add((long.Parse(m.Groups[1].Value), m.Groups[2].Value.Trim(), m.Groups[3].Value.Trim()));
                }
            }
            catch { }
            moves.Sort((a, b) => a.at.CompareTo(b.at));
            foreach (var c in old)
            {
                long at = DateTime.TryParseExact(c.id.Length >= 15 ? c.id.Substring(0, 15) : "", "yyyyMMdd-HHmmss", null, System.Globalization.DateTimeStyles.AssumeLocal, out var made)
                    ? new DateTimeOffset(made).ToUnixTimeSeconds() : new DateTimeOffset(new DateTime(c.updated, DateTimeKind.Local)).ToUnixTimeSeconds();
                var before = moves.LastOrDefault(x => x.at <= at);
                c.branch = before.to ?? (moves.Count > 0 ? moves[0].from : cur);
                Save(c);
            }
        }

        /// Archive: out of the list, kept on disk (the "Archived" list at the bottom); unarchive brings it back.
        public static void Archive(Chat c, bool on)
        {
            if (c == null || (on && BusyIn(c))) return;
            // a chat goes with its forks (the whole branch); a fork whose agent is working stays
            foreach (var x in Branch(c)) if (x == c || x.archived != on && !(on && BusyIn(x))) { x.archived = on; Save(x); }
            if (on && current != null && current.archived) { current = null; Open(Chats.FirstOrDefault() ?? Create()); }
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

        /// Open a chat in the window in use. Code that opens one (a fork, the next chat after a delete) goes through here too:
        /// `Opened` tells the window the person used last to show it.
        public static void Open(Chat c) => Open(c, current);
        /// `was`: the chat the window showed before — dropped if it is empty and no other window shows it.
        public static void Open(Chat c, Chat was)
        {
            if (c == null) return;
            if (was != null && was != c && was.Empty && !LiveAgentWindow.Shows(was.id)) all?.Remove(was.id);   // don't keep empty chats
            if (c.archived) { c.archived = false; Save(c); }   // opening an archived chat brings it back
            if (c != current) { SetCurrent(c); Opened?.Invoke(c); }
            TakeBack(c);   // what was said in the Claude app or a terminal since comes in
            Changed?.Invoke();
        }
        public static event Action<Chat> Opened;
        /// The chat of the FlexLab AI window in use (several windows can show their own chats): "Fix this", a commit message and
        /// the lines FlexLab itself writes go there.
        public static void SetCurrent(Chat c)
        {
            if (c == null || c == current) return;
            current = c;
            try { Directory.CreateDirectory(Dir); File.WriteAllText(CurrentFile, c.id); } catch { }
        }
        /// A window's chat by its id. A new empty chat isn't on disk: after a script reload it is that new chat again. Deleted: null.
        public static Chat Get(string id) => string.IsNullOrEmpty(id) || Deleted.Contains(id) ? null : All.TryGetValue(id, out var c) ? c : Create(id);
        // chats deleted lately: kept over script reloads and restarts (deleted.txt), so a window that still shows one — the chat
        // window, FlexLab AI's own page — doesn't bring it back as an empty chat by its id
        static HashSet<string> deleted; static List<string> deletedOrder;
        static string DeletedFile => Path.Combine(Dir, "deleted.txt");
        static HashSet<string> Deleted
        {
            get
            {
                if (deleted != null) return deleted;
                deletedOrder = new List<string>();
                try { if (File.Exists(DeletedFile)) deletedOrder = File.ReadAllLines(DeletedFile).Select(x => x.Trim()).Where(x => x.Length > 0).ToList(); } catch { }
                return deleted = new HashSet<string>(deletedOrder);
            }
        }
        /// The chats deleted lately (the newest last), for a window outside Unity to leave one it still shows.
        internal static IReadOnlyList<string> DeletedLately { get { _ = Deleted; return deletedOrder; } }
        static void MarkDeleted(string id)
        {
            if (!Deleted.Add(id)) return;
            deletedOrder.Add(id);
            if (deletedOrder.Count > 200) { deletedOrder.RemoveRange(0, deletedOrder.Count - 200); deleted = new HashSet<string>(deletedOrder); }
            try { Directory.CreateDirectory(Dir); File.WriteAllLines(DeletedFile, deletedOrder); } catch { }
        }
        /// A window's list, newest first: an empty chat shows only in the window that shows it.
        public static List<Chat> ChatsFor(Chat shown) => All.Values.Where(c => !c.archived && (c == shown || !c.Empty && OnBranch(c))).OrderByDescending(c => c.updated).ToList();
        /// New chat (the "+" button). If the open chat is still empty, it already is the new one.
        public static Chat NewChat() { var c = NewChat(Current); Open(c); return c; }
        /// A new chat for a window that shows `from` (null: a new window): `from` itself if it is still empty.
        public static Chat NewChat(Chat from) => from != null && from.Empty ? from : Create();
        public static void NewConversation() => NewChat();

        // ── a big list split over chats: the main chat opens up to 3 sub-chats; they write to each other and report to the main ──
        public const int MaxSubChats = 3;

        /// Sub-chats a main chat opens for independent tasks of one big request: each gets the plan and its task and works at once.
        public static string OpenChats(string fromId, string plan, JArray list)
        {
            if (list == null || list.Count == 0) return "chats: give plan and chats: [{title, task}]";
            if (!All.TryGetValue(fromId ?? "", out var main)) return "chats: no chat to open them from";
            if (main.sub) return "This chat was opened for one task: do it here (write to the main chat with `message` if it is too big).";
            int atWork = All.Values.Count(x => x.sub && x.parent == main.id && BusyIn(x));
            if (atWork + list.Count > MaxSubChats) return $"chats: at most {MaxSubChats} sub-chats at work ({atWork} now) — keep the rest for yourself or for after these";
            var titles = list.Select(y => ((string)y["title"])?.Trim()).Where(t => !string.IsNullOrEmpty(t)).ToList();
            if (titles.Count != list.Count || titles.Distinct(StringComparer.OrdinalIgnoreCase).Count() != titles.Count) return "chats: each needs its own title";
            // the request at work: its message and what the person added while it ran
            int a0 = main.lines.FindLastIndex(l => l.kind == Kind.Me && !l.queued && !l.midRun);
            var asked = a0 < 0 ? "" : string.Join("\n", main.lines.Skip(a0).Where(l => l.kind == Kind.Me && !l.queued).Select(l => l.text));
            if (asked.Length > 2000) asked = asked.Substring(0, 2000) + "…";
            foreach (var x in list)
            {
                var c = Create(); c.title = ((string)x["title"]).Trim(); c.parent = main.id; c.sub = c.owes = true; Save(c);
                var sibs = titles.Where(t => t != c.title).Select(t => "“" + t + "”").ToList();
                var brief = (string)x["task"] +
                    $"\n\n(You are a sub-chat of the chat “{main.Title}”, opened for this one task.) The person reads this chat: write to them and name `tasks` in the language of their message below. " +
                    $"`tasks` = what they asked that is yours (usually one line), not your steps (reading code, a Play check, notes).\nIts plan (the whole split):\n{plan}\n\nThe person's whole message was:\n{asked}\n\n" +
                    (sibs.Count > 0 ? $"Your siblings, at work at the same time: {string.Join(", ", sibs)}. " : "") +
                    "Do only your task; don't open chats. If you change something a sibling relies on, or one blocks you, write to it: message {to:\"<its title>\"}; " +
                    "a question for the main: message {to:\"main\"}. Start your final answer with one line — Done / Not done / Blocked / Question — and why; it is sent to the main by itself.";
                // the chat shows the person's own words and the main's brief as a note; the agent gets the whole brief
                if (Problem != null) { Add(c, Kind.Error, Problem); continue; }
                Add(c, Kind.Me, asked); Add(c, Kind.Step, $"from “{main.Title}”: " + (string)x["task"]);
                AgentSuggest.NewTurn(c.id); Start(c, brief, new List<string>());
            }
            Changed?.Invoke();
            return "Opened and working: " + string.Join(", ", titles.Select(t => "“" + t + "”")) + ". Do your own tasks now; each reports to you when it ends.";
        }

        /// A message from one chat of a split to another (the main and its sub-chats only).
        public static string Message(string fromId, string to, string text)
        {
            if (!All.TryGetValue(fromId ?? "", out var from) || string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(to)) return "message: give to and text";
            var main = from.sub && All.TryGetValue(from.parent ?? "", out var p) ? p : from;
            var subs = All.Values.Where(x => x.sub && x.parent == main.id).ToList();
            var target = to.Trim().ToLowerInvariant() == "main" ? main : subs.FirstOrDefault(x => string.Equals(x.Title, to.Trim().Trim('“', '”', '"'), StringComparison.OrdinalIgnoreCase));
            if (target == null || target == from)
                return "message: no such chat — use \"main\"" + (subs.Count(x => x != from) > 0 ? " or one of: " + string.Join(", ", subs.Where(x => x != from).Select(x => "“" + x.Title + "”")) : "");
            if (target.sub && from == main) { target.owes = true; Save(target); }   // more work from the main: reported again when done
            bool busy = BusyIn(target);
            Add(target, Kind.Step, $"message from “{from.Title}”: {text}");
            var said = $"(The chat “{from.Title}” writes:) {text}";
            if (busy) Send(RunOf(target), said); else Start(target, said, new List<string>());
            Changed?.Invoke();
            return "Sent to “" + target.Title + "”" + (busy ? " (it is working: it reads it now)." : " (it was idle: it starts on it).");
        }

        // a sub-chat's turn ended: the main hears how (once per piece of work it was given)
        static void Report(Chat c, string error)
        {
            if (c == null || !c.sub || !c.owes || waiting.ContainsKey(c.id) || !All.TryGetValue(c.parent ?? "", out var main)) return;
            c.owes = false; Save(c);
            var last = (c.lines.LastOrDefault(l => l.kind == Kind.Ai)?.text ?? "").Trim();
            // it ended on a question: the main gets the question itself (the first lines would be its preamble)
            int qi = last.LastIndexOf("QUESTION:", StringComparison.Ordinal);
            var q = error == null && LiveAgentWindow.AsksQuestion(last) ? (qi >= 0 ? last.Substring(qi) : string.Join("\n", last.Split('\n').TakeLast(8))).Trim() : null;
            var said = error != null ? "Not done — stopped: " + error : q != null ? "Question — " + q : string.Join("\n", last.Split('\n').Take(4));
            var text = $"(Report of your sub-chat “{c.Title}”:) {said}";
            Add(main, Kind.Step, $"report from “{c.Title}”: " + said.Split('\n')[0]);
            bool othersWork = All.Values.Any(x => x.sub && x.parent == main.id && x != c && BusyIn(x));
            if (BusyIn(main)) Send(RunOf(main), text);                    // the main is working: it reads it now
            else if (othersWork) RequestChanges.Note(main.id, text);      // idle, others still work: kept for its next turn, no turn for each
            else Start(main, text + "\n(FlexLab:) all your sub-chats have ended. Do what you kept for after them, bring your task list up to date, " +
                "then tell the person shortly: done, what waits for them (questions, commits), what couldn't be done here.", new List<string>());
        }

        // ── fork from a message, rewind, edit — like Claude Code. The original conversation's transcript is never changed:
        // a fork or a rewind gets a new conversation that is a copy of the transcript up to that point.

        /// Claude Code's own transcript of a conversation (<config>/projects/<project>/<session>.jsonl), or null.
        static string SessionFile(string session)
        {
            if (string.IsNullOrEmpty(session)) return null;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var d in new[] { Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"), Path.Combine(home, ".claude") }.Where(x => !string.IsNullOrEmpty(x)))
            {
                var p = Path.Combine(d, "projects"); if (!Directory.Exists(p)) continue;
                try { var f = Directory.GetFiles(p, session + ".jsonl", SearchOption.AllDirectories).FirstOrDefault(); if (f != null) return f; } catch { }
            }
            return null;
        }

        /// A new conversation: the chat's transcript up to (not including) the request of line `me`. Null if that point isn't found.
        static string CopyBefore(Chat chat, int me)
        {
            var f = SessionFile(chat.session); if (f == null) return null;
            var t = chat.lines[me].text ?? "";
            var needle = t.StartsWith("/") ? t.Split(' ', '\n')[0] : t.Length > 0 ? t : "look at the attached files";
            int occ = chat.lines.Take(me).Count(x => x.kind == Kind.Me && !x.queued && !x.midRun && (x.text ?? "") == t);
            var lines = File.ReadAllLines(f); int cut = -1, seen = 0;
            for (int i = 0; i < lines.Length && cut < 0; i++)
            {
                JObject o; try { o = JObject.Parse(lines[i]); } catch { continue; }
                if ((string)o["type"] != "user") continue;
                var c = o["message"]?["content"];
                var text = c?.Type == JTokenType.String ? (string)c : string.Join(" ", (c as JArray ?? new JArray()).Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]));
                bool own = text.Contains("Request: ") || (string)o["entrypoint"] == "sdk-cli" && (bool?)o["isMeta"] != true;
                if (!own || !text.Contains(needle)) continue;
                if (seen++ == occ) cut = i;
            }
            if (cut < 0) return null;
            var id = Guid.NewGuid().ToString();
            var copy = lines.Take(cut).Select(l => { try { var o = JObject.Parse(l); if (o["sessionId"] != null) o["sessionId"] = id; return o.ToString(Newtonsoft.Json.Formatting.None); } catch { return l; } });
            File.WriteAllLines(Path.Combine(Path.GetDirectoryName(f), id + ".jsonl"), copy);
            return id;
        }

        static Line CopyLine(Line l) => new Line { kind = l.kind, text = l.text, at = l.at, ticks = l.ticks, midRun = l.midRun, files = new List<string>(l.files ?? new List<string>()), checkpoint = l.checkpoint,
            tool = l.tool, toolId = l.toolId, detail = l.detail, result = l.result, failed = l.failed };

        /// "Fork from here": a new chat with this request and everything before it; the original stays as it is.
        public static string ForkAt(Chat from, int me)
        {
            if (from == null || BusyIn(from) || me < 0 || me >= from.lines.Count) return "can't fork while the agent is working";
            int next = from.lines.FindIndex(me + 1, x => x.kind == Kind.Me && !x.queued && !x.midRun);
            string session = null; bool fork = false;
            if (!string.IsNullOrEmpty(from.session))
            {
                if (next < 0) { session = from.session; fork = true; }   // the last request: the whole conversation, as a new one
                else if ((session = CopyBefore(from, next)) == null) return "couldn't find that point in the conversation";
            }
            var c = Create();
            c.title = ForkTitle(from); c.parent = from.id; c.session = session; c.fork = fork; c.facts = session != null ? from.facts : null; c.ctxMax = from.ctxMax;
            c.lines = from.lines.Take(next < 0 ? from.lines.Count : next).Where(l => !l.queued).Select(CopyLine).ToList();
            Save(c); Open(c);
            return null;
        }

        /// Rewind to before the request of line `me`: the chat and its conversation go back (a new conversation copied up to there),
        /// the request's text goes back into the input; with files — what that request changed is taken back first (UndoRequest).
        public static string Rewind(Chat chat, int me, bool files)
        {
            if (files) return UndoRequest(chat, me);
            if (chat == null || BusyIn(chat)) return "can't rewind while the agent is working";
            var l = chat.lines[me];
            bool earlier = chat.lines.Take(me).Any(x => x.kind == Kind.Me && !x.queued);
            string session = null;
            if (!string.IsNullOrEmpty(chat.session) && earlier && (session = CopyBefore(chat, me)) == null) return "couldn't find that point in the conversation";
            if (RunOf(chat) is Run run) { Kill(run); Forget(run); SaveRuns(); }   // its process holds the old conversation
            chat.session = session; if (session == null) chat.facts = null;
            chat.lines.RemoveRange(me, chat.lines.Count - me); chat.ctx = 0;
            Save(chat);
            Unsent = l.text;
            Changed?.Invoke();
            return null;
        }

        /// The request a chat works on now (its last message that started work), and its title — for RequestChanges.
        /// By the Claude Code session (hooks) or by the chat id (the `run` tool). (null, 0, null) when there is none.
        public static (string chat, long req, string title) RequestOf(string session, string chatId)
        {
            Chat c = null;
            if (!string.IsNullOrEmpty(chatId)) All.TryGetValue(chatId, out c);
            if (c == null && !string.IsNullOrEmpty(session)) c = All.Values.FirstOrDefault(x => x.session == session && Runs.ContainsKey(x.id));
            if (c == null && string.IsNullOrEmpty(session) && string.IsNullOrEmpty(chatId))
            {   // a `run` the editor itself carried over a script reload: the one chat at work, if there is just one
                var working = Runs.Values.Where(r => r.working).ToList();
                if (working.Count == 1) All.TryGetValue(working[0].chat, out c);
            }
            var me = c?.lines.FindLast(x => x.kind == Kind.Me && !x.queued && !x.midRun);
            return me == null ? (null, 0, null) : (c.id, me.ticks, (me.text ?? "").Split('\n')[0]);
        }

        /// Answers for UndoRequest's dialog without showing it (tests, the FlexLab AI window outside Unity, which asks on its page):
        /// 0 undo, 1 cancel, 2 undo and overwrite the conflicting files.
        public static int? UndoAnswer;

        /// What UndoRequest asks before the rewind of the request at `me`: the title, the text, and its buttons (answers 0, 1, 2 in order).
        internal static (string title, string msg, string[] buttons) UndoQuestion(Chat chat, int me)
        {
            var l = chat.lines[me];
            bool last = !chat.lines.Skip(me + 1).Any(x => x.kind == Kind.Me && !x.queued && !x.midRun);
            var log = RequestChanges.Of(l.ticks);
            var plan = log != null ? RequestChanges.PlanUndo(log) : new List<RequestChanges.Plan>();
            var todo = plan.Where(p => p.what != RequestChanges.Outcome.Nothing).ToList();
            bool conflicts = todo.Any(p => p.what is RequestChanges.Outcome.Conflict or RequestChanges.Outcome.Kept);
            var title = "Rewind “" + Short((l.text ?? "").Split('\n')[0], 70) + "”?";
            string msg = todo.Count == 0
                ? (log == null ? "FlexLab has no record of file changes for this message (it was sent before Rewind recorded them, or it changed nothing).\n\n"
                               : "Nothing of this request is left to undo — its changes are gone already.\n\n")
                : "These changes of FlexLab AI go back:\n" + RequestChanges.Describe(todo) +
                  "\nYour own edits, other chats' and later requests' changes elsewhere in these files stay.\n\n";
            msg += last ? "Then the chat goes back to before this message, and its text returns to the input to edit."
                        : "The chat stays as it is (later requests are still there); FlexLab AI is told what was undone.";
            if (conflicts) return (title, msg + "\n\n“Undo all” also puts the conflicting files back to before this request — the later edits in them are lost.", new[] { "Undo", "Cancel", "Undo all" });
            return (title, msg, new[] { todo.Count == 0 && !last ? "OK" : "Rewind", "Cancel" });
        }

        /// Rewind of one request: what FlexLab AI changed for the message at `me` — files it edited or made, scene and asset
        /// changes of its `run` calls — is taken back as a reverse patch (RequestChanges): the person's later edits, other chats'
        /// changes and later requests' changes elsewhere in those files stay. One confirmation lists what goes. The last request
        /// of the chat: the conversation goes back to before it too and its text returns to the input (like Edit); an earlier
        /// one: the conversation stays (the later requests are still there and their work stays) and the agent is told next time.
        /// In Play: the Play FlexLab AI entered is left first; the person's own Play — "leave Play first".
        public static string UndoRequest(Chat chat, int me)
        {
            if (chat == null || me < 0 || me >= chat.lines.Count) return null;
            if (BusyIn(chat)) return "can't rewind while the agent is working in this chat";
            var l = chat.lines[me];
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                if (!SessionState.GetBool(AgentPlay.AgentPlayKey, false)) return "Leave Play first, then Rewind (scenes and scripts go back outside Play).";
                Add(chat, Kind.Step, "leaving the Play FlexLab AI started, then rewinding");
                EditorApplication.ExitPlaymode();
                var id = chat.id; var ticks = l.ticks;
                void After()
                {
                    if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
                    EditorApplication.update -= After;
                    if (!All.TryGetValue(id, out var c)) return;
                    var at = c.lines.FindIndex(x => x.ticks == ticks && x.kind == Kind.Me);
                    if (at >= 0 && UndoRequest(c, at) is string err) Say(err);
                }
                EditorApplication.update += After;
                return null;
            }
            bool last = !chat.lines.Skip(me + 1).Any(x => x.kind == Kind.Me && !x.queued && !x.midRun);
            var log = RequestChanges.Of(l.ticks);
            var plan = log != null ? RequestChanges.PlanUndo(log) : new List<RequestChanges.Plan>();
            var todo = plan.Where(p => p.what != RequestChanges.Outcome.Nothing).ToList();
            var ask = Short((l.text ?? "").Split('\n')[0], 70);
            var (title, msg, buttons) = UndoQuestion(chat, me);
            int answer = UndoAnswer ?? (buttons.Length == 3
                ? EditorUtility.DisplayDialogComplex(title, msg, buttons[0], buttons[1], buttons[2])
                : EditorUtility.DisplayDialog(title, msg, buttons[0], buttons[1]) ? 0 : 1);
            if (answer == 1 || (todo.Count == 0 && !last)) return null;
            string said = null;
            if (todo.Count > 0) said = RequestChanges.Apply(log, plan, overwrite: answer == 2);
            bool clean = log == null || log.undone || todo.Count == 0;
            if (last && clean)
            {   // like Edit: the conversation goes back too, the message returns to the input
                var earlierUndos = chat.lines.Skip(me + 1).Where(x => x.kind == Kind.Done && (x.text ?? "").StartsWith("↶ Rewind of")).Select(x => x.text).ToList();   // rewinds of earlier requests stay told
                var err = Rewind(chat, me, false);
                if (err != null) { if (said != null) Add(chat, Kind.Done, "↶ " + said); return err; }
                foreach (var t in earlierUndos) Add(chat, Kind.Done, t);
                if (said != null) Add(chat, Kind.Done, "↶ " + said);
            }
            else if (said != null)
            {
                Add(chat, Kind.Done, "↶ Rewind of “" + ask + "”: " + said);
                RequestChanges.Note(chat.id, "(The person rewound your earlier request “" + ask + "” in this chat, so its file and scene changes are taken back: " + said +
                    " Read the files again before changing them; don't redo that work unless asked.)");
            }
            Changed?.Invoke();
            return null;
        }

        /// A copy of a chat to try another way: the same history, and from the next request on its own conversation (the original stays as it was).
        public static Chat Fork(Chat from)
        {
            if (from == null || from.Empty) return null;
            var c = Create();
            c.title = ForkTitle(from); c.parent = from.id; c.session = from.session; c.facts = from.facts; c.ctx = from.ctx; c.ctxMax = from.ctxMax;
            c.fork = !string.IsNullOrEmpty(from.session);
            c.lines = from.lines.Where(l => !l.queued).Select(CopyLine).ToList();
            Save(c); Open(c); return c;
        }

        /// A fork's title: the original's (the list shows it indented under the original). An older fork's "↳ " or " (fork)" goes.
        static string ForkTitle(Chat from)
        {
            var t = from.Title.Trim();
            if (t.StartsWith("↳")) t = t.Substring(1).Trim();
            if (t.EndsWith(" (fork)")) t = t.Substring(0, t.Length - 7).TrimEnd();
            return t;
        }

        /// The chats forked from this one (direct forks only).
        public static List<Chat> ForksOf(Chat c) => c == null ? new List<Chat>() : All.Values.Where(x => x.parent == c.id).ToList();
        /// This chat and every fork under it, at any depth.
        public static List<Chat> Branch(Chat c)
        {
            var list = new List<Chat>(); if (c == null) return list;
            var stack = new Stack<Chat>(); stack.Push(c);
            while (stack.Count > 0) { var x = stack.Pop(); if (list.Contains(x)) continue; list.Add(x); foreach (var f in ForksOf(x)) stack.Push(f); }
            return list;
        }

        public static void Rename(Chat c, string title) { if (c == null || string.IsNullOrWhiteSpace(title)) return; c.title = title.Trim(); Save(c); WriteTitle(c); Changed?.Invoke(); }
        public static void Delete(Chat c)
        {
            if (c == null || BusyIn(c)) return;
            try { var f = FileOf(c); if (File.Exists(f)) File.Delete(f); } catch { }
            All.Remove(c.id); MarkDeleted(c.id);
            foreach (var x in All.Values.Where(x => x.parent == c.id).ToList()) { x.parent = null; Save(x); }   // its forks stay, as top-level chats
            if (current == c) { current = null; Open(All.Values.OrderByDescending(x => x.updated).FirstOrDefault() ?? Create()); }
            Changed?.Invoke();
        }

        static Chat Create(string id = null) { var c = new Chat { id = id ?? DateTime.Now.ToString("yyyyMMdd-HHmmss-") + Guid.NewGuid().ToString("N").Substring(0, 6), updated = DateTime.Now.Ticks, branch = GitBranch }; All[c.id] = c; return c; }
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
                try
                {
                    var c = JsonUtility.FromJson<Chat>(File.ReadAllText(f)); if (c == null || string.IsNullOrEmpty(c.id)) continue;
                    all[c.id] = c;
                    // pictures and files of earlier chats still in temporary folders: kept now, while they are there
                    bool moved = false;
                    foreach (var l in c.lines) if (l.files != null) for (int i = 0; i < l.files.Count; i++)
                        if (!IsObjectRef(l.files[i]) && Keep(l.files[i]) is var k && k != l.files[i]) { l.files[i] = k; moved = true; }
                    if (moved) Save(c);
                }
                catch { }
            TagOldChats();
        }

        static string AutoTitle(Chat c)
        {
            var first = c.lines.FirstOrDefault(l => l.kind == Kind.Me)?.text ?? "";
            first = first.Split('\n')[0].Trim();
            return first.Length > 48 ? first.Substring(0, 46).TrimEnd() + "…" : first;
        }

        /// Over 600 lines: the oldest tool steps of earlier requests go first, so what the person and the agent said stays
        /// (a long night's work lost its whole start before); only past 2000 lines do the oldest messages go too.
        static void Trim(Chat c)
        {
            int lastMe = c.lines.FindLastIndex(x => x.kind == Kind.Me), over = c.lines.Count - 600, removed = 0;
            for (int i = 0; i < lastMe && removed < over; )
                if (c.lines[i].kind == Kind.Step) { c.lines.RemoveAt(i); lastMe--; removed++; } else i++;
            if (c.lines.Count > 2000) { removed += c.lines.Count - 2000; c.lines.RemoveRange(0, c.lines.Count - 2000); }
            if (removed == 0) return;
            // line marks kept by index move with the lines
            if (planMark.TryGetValue(c.id, out var pm)) planMark[c.id] = Math.Max(0, pm - removed);
            foreach (var k in taskLine.Keys.Where(k => k.StartsWith(c.id + "\u0001")).ToList()) taskLine[k] = Math.Max(0, taskLine[k] - removed);
        }

        internal static Line Add(Chat c, Kind k, string text, List<string> files = null, bool queued = false)
        {
            if (c == null || (string.IsNullOrWhiteSpace(text) && (files == null || files.Count == 0))) return null;
            var line = new Line { kind = k, text = (text ?? "").Trim(), at = DateTime.Now.ToString("HH:mm"), ticks = DateTime.Now.Ticks, files = files?.ToList() ?? new List<string>(), queued = queued };
            c.lines.Add(line);
            if (k == Kind.Error && !text.StartsWith("Stopped.")) FlexReport.Agent(text);   // FlexLab AI failures go to the FlexLab team too (not the person's own Stop)
            if (c.lines.Count > 600) Trim(c);
            if (string.IsNullOrWhiteSpace(c.title) && k == Kind.Me) c.title = AutoTitle(c);
            c.updated = DateTime.Now.Ticks;
            if (!All.ContainsKey(c.id)) All[c.id] = c;
            Save(c); Changed?.Invoke();
            return line;
        }

        /// Ask the agent in the open chat. It works in the project folder; the rules come from the project's CLAUDE.md (FlexLab section).
        /// While the agent works in this chat, the message waits and goes right after (like a clarification).
        public static void Ask(string text, List<string> files = null) => Ask(Current, text, files);
        /// Ask the agent in this chat (the one a window shows, the one a question card belongs to).
        public static void Ask(Chat chat, string text, List<string> files = null) => Ask(chat, text, files, null);
        internal static void Ask(Chat chat, string text, List<string> files, string ask)
        {
            files ??= new List<string>();
            if (string.IsNullOrWhiteSpace(text) && files.Count == 0) return;
            chat ??= Current;
            if (Problem != null) { Add(chat, Kind.Error, Problem); return; }
            // the message shows in the chat at once; the work before it reaches the agent (copies, a checkpoint, project facts, starting
            // Claude Code) runs right after the window has drawn it (Deliver)
            var line = Add(chat, Kind.Me, text, files, queued: true);
            line.send = "sending"; line.ask = ask; Save(chat);
            Sending(chat, line);
        }

        // messages shown but not handed to the agent yet, in the order written
        static readonly List<(string chat, long ticks)> sending = new();
        static double deliverAt; static bool pumping;
        static void Sending(Chat chat, Line line)
        {
            if (!sending.Contains((chat.id, line.ticks))) sending.Add((chat.id, line.ticks));
            deliverAt = EditorApplication.timeSinceStartup + 0.08;   // a few frames: the window draws the message first
            if (!pumping) { pumping = true; EditorApplication.update += Pump; }
        }
        static void Pump()
        {
            if (EditorApplication.timeSinceStartup < deliverAt) return;
            while (sending.Count > 0)
            {
                var (id, ticks) = sending[0]; sending.RemoveAt(0);
                if (All.TryGetValue(id, out var chat) && chat.lines.FirstOrDefault(x => x.ticks == ticks && x.kind == Kind.Me && x.send == "sending") is Line line) Deliver(chat, line);
                if (EditorApplication.timeSinceStartup >= deliverAt + 5) break;   // a slow one: the rest on the next frames
            }
            if (sending.Count == 0) { EditorApplication.update -= Pump; pumping = false; }
        }
        /// A message drawn as "sending" that nothing is handing over (a script reload or a Unity restart came between): it goes now.
        public static void StillSending(Chat chat, Line line)
        {
            if (chat != null && line != null && line.send == "sending" && !sending.Contains((chat.id, line.ticks))) Sending(chat, line);
        }

        /// Hands a shown message to the agent: a new request, or a word to the one at work, or it waits for the Claude app.
        static void Deliver(Chat chat, Line line)
        {
            var text = line.text;
            try
            {
                var files = line.files.Select(f => IsObjectRef(f) || ScenePins.IsRef(f) ? f : Keep(f)).ToList();   // what you send stays in the chat (and the agent reads the kept copy)
                line.files = files;
                chat.lines.Remove(line);   // what came from the Claude app meanwhile goes before it (TakeBack)
                if (!BusyIn(chat) && HoldIfBusy(chat, line)) return;   // the conversation is working in the Claude app now: it waits (LiveAgentClaudeApp)
                chat.lines.Add(line); line.queued = false; line.send = null; line.sendWhy = null;
                chat.updated = DateTime.Now.Ticks; Save(chat); Changed?.Invoke();
                AgentSuggest.NewTurn(chat.id);
                if (BusyIn(chat))
                {
                    line.midRun = true; Save(chat);   // part of the request at work: no fork/rewind point of its own   // it is working on this chat: the message reaches it now, in the middle of the work, like typing into Claude Code
                    if (!Send(RunOf(chat), "(The person adds while you work — a correction: just follow it; a new thing: into `tasks`, then yours after the current one, or its own sub-chat if independent and big.) " + (string.IsNullOrWhiteSpace(text) ? "look at the attached files." : text) +
                        (files.Count == 0 ? "" : "\nAttached:\n" + string.Join("\n", files.Select(f => "- " + AttachInfo(f))))))
                        Failed(chat, line, "couldn't pass it to the agent at work");
                    return;
                }
                Start(chat, text, files);
                if (!string.IsNullOrEmpty(line.send)) return;
                var task = text.Trim().Split('\n')[0];
                RoomHistory.Mine("asked FlexLab AI: " + (task.Length > 70 ? task.Substring(0, 70) + "…" : task), "ai:" + chat.id);
            }
            catch (Exception e)
            {
                if (!chat.lines.Contains(line)) chat.lines.Add(line);
                Failed(chat, line, e.Message);
            }
        }

        /// The message didn't reach the agent, or it was refused before any answer: the message shows why, with Resend and Edit.
        static void Failed(Chat chat, Line line, string why)
        {
            line.send = "failed"; line.sendWhy = (why ?? "").Trim(); line.queued = true; line.midRun = false;
            FlexReport.Agent(line.sendWhy);
            Save(chat); Changed?.Invoke();
        }
        /// A refusal or failure at the end of a turn: on the request's own message when nothing came back for it (true), else false.
        static bool FailedAtOnce(Chat chat, string why)
        {
            if (chat == null) return false;
            int me = chat.lines.FindLastIndex(x => x.kind == Kind.Me && !x.queued && !x.midRun);
            if (me < 0 || chat.lines.Skip(me + 1).Any(x => x.kind == Kind.Ai || x.kind == Kind.Step || x.kind == Kind.Plan || x.kind == Kind.Check || x.kind == Kind.Files)) return false;
            Failed(chat, chat.lines[me], why); return true;
        }
        /// Resend a message that failed: the same message, the same attachments.
        public static void Resend(Chat chat, Line line)
        {
            if (chat == null || line == null || line.send != "failed") return;
            line.send = "sending"; line.sendWhy = null; Save(chat); Changed?.Invoke();
            Sending(chat, line);
        }
        /// Edit a message that failed: it leaves the chat, its text and attachments go back into the input.
        public static void EditFailed(Chat chat, Line line)
        {
            if (chat == null || line == null || line.send != "failed") return;
            chat.lines.Remove(line); Save(chat);
            Unsent = line.text; UnsentFiles = line.files.Where(f => !ScenePins.IsRef(f)).ToList();
            Changed?.Invoke();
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
            if (ScenePins.IsRef(a)) return ScenePins.Label(a);
            if (!IsObjectRef(a)) { var t = a.TrimEnd('/', '\\'); return t.Substring(t.LastIndexOfAny(new[] { '/', '\\' }) + 1); }   // no Path call: Windows throws on odd characters
            var f = a.Substring(4).Split('|'); var pth = f[1].Split(new[] { "@@" }, StringSplitOptions.None)[0]; var name = pth.Substring(pth.LastIndexOf('/') + 1);
            return f.Length > 4 ? $"{f[4]} ({name})" : name;
        }
        /// One line about an attachment — for the tooltip and for the agent.
        public static string AttachInfo(string a)
        {
            if (ScenePins.IsRef(a)) return ScenePins.Info(a);
            if (!IsObjectRef(a)) return a.StartsWith("Assets/") || a.StartsWith("Packages/") ? AgentContext.AssetInfo(a) : a + (Directory.Exists(a) ? "  (folder)" : "");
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

        static void Start(Chat chat, string text, List<string> files) => Start(chat, text, files, false);
        // how long the last request took to prepare (Unity waits meanwhile): logged when it is over a second
        static string prepNote = "";
        static void NotePrep(Stopwatch sw, double tCheck)
        {
            if (sw.Elapsed.TotalSeconds < 1) return;
            FlexLog.Log($"[live] FlexLab AI: the request took {sw.Elapsed.TotalSeconds:0.0} s to prepare (checkpoint {tCheck:0.0} s, {prepNote})");
        }
        static void Start(Chat chat, string text, List<string> files, bool raw)
        {
            var prep = Stopwatch.StartNew(); prepNote = "";
            // the project as it is before this request: "Revert this request" goes back here
            var me = chat.lines.FindLast(x => x.kind == Kind.Me);
            if (me != null && me.checkpoint == null) me.checkpoint = Autosave.Checkpoint(Autosave.AgentRef, "before FlexLab AI: " + (text ?? "").Split('\n')[0]);
            double tCheck = prep.Elapsed.TotalSeconds;
            Directory.CreateDirectory(Dir);
            var root = Path.GetFullPath(".");
            var model = Model == "auto" ? "opus" : Model;   // Auto = the strongest model: a short ask is often a new mechanic too
            var setup = model + "|" + Effort + "|" + Access + (AgentSuggest.Flag ? "|suggest" : "") + "|" + RulesStamp() + "|ctx|" + FlexConnect.Port;   // FlexLab updated (or its port moved: the hooks and tools address are baked into the process): a new process, so the new rules and tools reach it
            var run = RunOf(chat);
            if (run != null && Alive(run) && run.setup == setup)
            {   // its process is still there (the chat was used a moment ago): the request goes straight into it
                run.working = true; run.gotResult = false; run.answeredEarly = false; run.endSeen = run.stopPassed = false; run.lastRaw = null; run.now = "thinking"; run.stopping = 0; run.thinkTok = 0; run.outTok = run.msgTok = 0; run.partial = null;
                run.startedAt = (float)EditorApplication.timeSinceStartup; SaveRuns();
                if (!SendAsk(run, text, files, chat, raw)) { run.working = false; run.now = null; SaveRuns(); throw new IOException("couldn't write the message where Claude Code reads it"); }
                NotePrep(prep, tCheck);
                Hot.HotReload.KeepAwakeForAgent(); Changed?.Invoke();
                return;
            }
            if (run != null) Kill(run);   // gone, or the model/effort/access changed: a new process (the conversation goes on with --resume)
            var stamp = $"{DateTime.Now:HHmmss}-{Guid.NewGuid().ToString("N").Substring(0, 6)}";   // each process its own files, even two started in the same second
            var inp = Path.GetFullPath(Path.Combine(Dir, $"in-{stamp}.jsonl"));
            var outp = Path.GetFullPath(Path.Combine(Dir, $"run-{stamp}.jsonl"));
            File.WriteAllText(inp, "", new UTF8Encoding(false));
            run = new Run { chat = chat.id, inFile = inp, outFile = outp, setup = setup, working = true, now = "thinking", startedAt = (float)EditorApplication.timeSinceStartup, clean = true };
            if (!SendAsk(run, text, files, chat, raw)) throw new IOException("couldn't write the message where Claude Code reads it");
            var args = new List<string> { "--print", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages", "--model", model };
            // FlexLab's own tools (checks in the game with their pictures in the reply) as an MCP server in this editor
            // JSON options go as files, not in the command line: no quoting trouble in cmd.exe on Windows
            string Cfg(string name, string json) { var f = Path.GetFullPath(Path.Combine(Dir, $"cfg-{stamp}-{name}.json")); File.WriteAllText(f, json, new UTF8Encoding(false)); return f; }
            var flexMcp = Cfg("mcp", "{\"mcpServers\":{" + (McpRelay.Wrap(AgentPermission.Entry(AgentMcp.ConfigEntry(), chat.id)) ?? "") + "}}");
            var access = Access;
            if (access == "bypass" || access == "auto")
            {   // like the person's own Claude Code: their MCP servers, skills and plugins load as usual. Full: every command and
                // program is allowed. Auto: Claude Code's own check lets safe steps go; a risky one asks on a card in the chat.
                args.AddRange(new[] { "--permission-mode", access == "bypass" ? "bypassPermissions" : "auto", "--mcp-config", flexMcp });
                if (access == "auto") args.AddRange(new[] { "--permission-prompt-tool", AgentPermission.ToolName, "--allowedTools", "mcp__flexlab" });
                // benchmarks: the same tools for every contender — none of the person's own MCP servers
                if (Environment.GetEnvironmentVariable("FLEXLAB_AGENT_NO_MCP") == "1") args.Add("--strict-mcp-config");
            }
            else
                args.AddRange(new[] { "--permission-mode", access == "plan" ? "plan" : access == "manual" ? "manual" : "acceptEdits",   // plan: the card for ExitPlanMode starts the work
                    "--strict-mcp-config", "--mcp-config", flexMcp,
                    "--permission-prompt-tool", AgentPermission.ToolName,   // anything else: a card in the chat (Allow / Allow for this chat / Deny)
                    "--allowedTools", access == "manual" ? "Read,Glob,Grep,TodoWrite,Task,WebSearch,WebFetch,Skill,mcp__flexlab,Bash(ls:*),Bash(grep:*),Bash(rg:*),Bash(head:*),Bash(tail:*),Bash(wc:*),Bash(git status:*),Bash(git diff:*),Bash(git log:*)" : "Read,Edit,Write,Glob,Grep,TodoWrite,Task,WebSearch,WebFetch,Skill,mcp__flexlab,Bash(unity:*),Bash(sleep:*),Bash(ls:*),Bash(touch:*),Bash(grep:*),Bash(rg:*),Bash(head:*),Bash(tail:*),Bash(wc:*),Bash(mkdir:*),Bash(git status:*),Bash(git diff:*),Bash(git log:*)" });
            // scene/asset files are never edited as text (Unity has them open) — blocked, not only asked; scene files aren't read either
            args.Add("--disallowedTools"); args.Add(string.Join(",", new[] { "unity", "prefab", "mat", "asset", "controller", "anim" }.SelectMany(x => new[] { $"Edit(**/*.{x})", $"Write(**/*.{x})" }).Concat(new[] { "Read(**/*.unity)", "Bash(git push:*)", "Bash(gh pr create:*)", "Bash(gh repo sync:*)" })
                // another Unity MCP would change this editor past FlexLab's locks, rewind and checks: FlexLab's own tools do that work here
                .Concat(new[] { "mcp__unity", "mcp__unity-mcp", "mcp__unityMCP", "mcp__UnityMCP", "mcp__mcp-unity", "mcp__unity-synaptic", "mcp__Unity", "mcp__unity_mcp", "mcp__mcp-for-unity" })
                .Concat(new[] { "CronCreate", "CronDelete", "CronList", "RemoteTrigger", "ScheduleWakeup", "Artifact", "ArtifactComments", "ArtifactData", "DesignSync", "PushNotification", "Workflow", "EnterWorktree", "ExitWorktree", "NotebookEdit" })));
            // the FlexLab rules go with every run — they work even if nobody copied them into CLAUDE.md
            if (RulesFile() is string rules)
            {
                args.Add("--append-system-prompt-file"); args.Add(rules);
            }
            if (Array.IndexOf(Efforts, Effort) >= 0) { args.Add("--effort"); args.Add(Effort); }
            if (setup.EndsWith("|suggest")) args.Add("--prompt-suggestions");   // after each turn: a guess at the next request, for the input (AgentSuggest)
            // commits are the person's: no "Co-Authored-By: Claude" or "Generated with Claude" lines
            var settings = new JObject { ["includeCoAuthoredBy"] = false, ["attribution"] = new JObject { ["commit"] = "", ["pr"] = "" } };
            // two chats at once never change one file: before each edit Claude Code asks this editor (a hook) whether another chat holds it
            run.hooks = AgentMcp.HookCommand() != null;
            if (AgentMcp.HookCommand() is string hook)
                settings["hooks"] = new JObject { ["PreToolUse"] = new JArray { new JObject { ["matcher"] = "Edit|Write|NotebookEdit|Bash",
                    ["hooks"] = new JArray { new JObject { ["type"] = "command", ["command"] = hook } } } },
                    // in Play a saved .cs is compiled at once: its errors come back with the write, not at the next check
                    ["PostToolUse"] = new JArray { new JObject { ["matcher"] = "Edit|Write|Bash",
                    ["hooks"] = new JArray { new JObject { ["type"] = "command", ["command"] = hook } } } },
                    // before it finishes: a task list left at "0/7" while the answer says all is done gets brought up to date
                    ["Stop"] = new JArray { new JObject { ["hooks"] = new JArray { new JObject { ["type"] = "command", ["command"] = hook } } } },
                    // FlexLab's context for each message (SendAsk): one hook per part, Claude Code takes up to 10,000 characters from each
                    ["UserPromptSubmit"] = new JArray { new JObject { ["hooks"] = new JArray(Enumerable.Range(0, CtxParts).Select(i =>
                        new JObject { ["type"] = "command", ["command"] = $"{hook}/ctx/{stamp}/{i}" })) } } };
            args.Add("--settings"); args.Add(Cfg("settings", settings.ToString(Newtonsoft.Json.Formatting.None)));
            if (!string.IsNullOrEmpty(chat.session)) { args.Add("--resume"); args.Add(chat.session); if (chat.fork) { args.Add("--fork-session"); chat.fork = false; } }
            // attached files and folders outside the project: let the agent read them
            foreach (var dir in files.Where(f => !IsObjectRef(f) && !ScenePins.IsRef(f)).Select(f => Directory.Exists(f) ? f : Path.GetDirectoryName(f)).Where(d => !string.IsNullOrEmpty(d)).Distinct())
                if (!Path.GetFullPath(dir).StartsWith(root + Path.DirectorySeparatorChar)) { args.Add("--add-dir"); args.Add(dir); }
            bool windows = Application.platform == RuntimePlatform.WindowsEditor;
            // Windows: backslashes before a closing quote are doubled (D:\ would otherwise eat the quote)
            string Q(string a) => windows ? "\"" + Regex.Replace(a.Replace("\"", "\\\""), @"(\\+)$", "$1$1") + "\"" : "'" + a.Replace("'", "'\\''") + "'";
            // its input is a file the requests are appended to, followed as it grows (tail -f / Get-Content -Wait)
            var feed = windows ? "powershell -NoProfile -Command \"Get-Content -LiteralPath '" + inp.Replace("'", "''") + "' -Wait -Encoding UTF8\""
                               : "tail -n +1 -f " + Q(inp);
            // the follower outlives Claude Code (it only ends on its next write), so the shell can't tell that Claude Code exited:
            // a last line in its output says so — FlexLab then ends the request with Claude Code's own error instead of waiting
            var claude = Q(ClaudePath) + " " + string.Join(" ", args.Select(Q)) + " > " + Q(outp) + " 2>&1";
            var cmd = windows ? feed + " | (" + claude + " & echo " + ExitLine + ">> " + Q(outp) + ")"
                              : feed + " | { " + claude + "; echo '" + ExitLine + "' >> " + Q(outp) + "; }";
            var psi = windows ? new ProcessStartInfo("cmd.exe", "/c \"" + cmd + "\"") : new ProcessStartInfo("/bin/sh", "-c " + Q(cmd));
            psi.WorkingDirectory = root; psi.UseShellExecute = false; psi.CreateNoWindow = true;
            psi.EnvironmentVariables["PATH"] = ShellPath();
            psi.EnvironmentVariables["DISABLE_AUTOUPDATER"] = "1"; SubscriptionOnly(psi);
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
                var pid = windows ? StartNoInherit(psi) : Process.Start(psi).Id;
                run.pid = pid; run.pidStart = StartOf(pid); Runs[chat.id] = run; SaveRuns(); NotePid(pid, run.pidStart);
                NotePrep(prep, tCheck);
                Hot.HotReload.KeepAwakeForAgent();
                CleanOldRuns();
                Changed?.Invoke();
            }
            catch (Exception e) { if (!FailedAtOnce(chat, "Couldn't start Claude Code: " + e.Message)) Add(chat, Kind.Error, "Couldn't start Claude Code: " + e.Message); }
        }

        /// Windows: starts the chat's process without handing it Unity's handles. Process.Start (UseShellExecute = false) gives every
        /// inheritable handle Unity has to the long-lived chain (cmd, the feed, Claude Code and its children) — the game's own sockets
        /// too (FishNet's UDP, FMOD's TCP): the next Play found its ports taken for as long as the chat lived, even after Unity ended.
        /// The chain's input and output are files and cmd's own pipe, so no handle needs to cross. Every long-lived program FlexLab
        /// starts on Windows goes through here (the dictation browser, the tools front, the tunnel); its output can't be redirected.
        internal static int StartNoInherit(ProcessStartInfo psi)
        {
            // the variables as set on psi; Mono's StringDictionary may hold its keys lowercased: each gets Unity's own spelling of it,
            // or upper case for one FlexLab added (git reads GIT_CONFIG_* by exact name)
            var own = System.Environment.GetEnvironmentVariables().Keys.Cast<string>().GroupBy(k => k, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var env = new StringBuilder();
            foreach (var k in psi.EnvironmentVariables.Keys.Cast<string>().OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
                if (psi.EnvironmentVariables[k] is string v)
                    env.Append(own.TryGetValue(k, out var name) ? name : k.ToUpperInvariant()).Append('=').Append(v).Append('\0');
            env.Append('\0');
            var block = System.Runtime.InteropServices.Marshal.StringToHGlobalUni(env.ToString());
            try
            {
                var si = new StartupInfo { cb = System.Runtime.InteropServices.Marshal.SizeOf<StartupInfo>() };
                var line = new StringBuilder("\"" + psi.FileName + "\" " + psi.Arguments);
                const uint CreateNoWindow = 0x08000000, CreateUnicodeEnvironment = 0x00000400;
                if (!CreateProcessW(null, line, IntPtr.Zero, IntPtr.Zero, false, CreateNoWindow | CreateUnicodeEnvironment, block, psi.WorkingDirectory, ref si, out var pi))
                    throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                CloseHandle(pi.hThread); CloseHandle(pi.hProcess);
                return pi.dwProcessId;
            }
            finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(block); }
        }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        struct StartupInfo
        {
            public int cb; public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }
        struct ProcessInformation { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern bool CreateProcessW(string app, StringBuilder cmdLine, IntPtr procAttr, IntPtr threadAttr, bool inheritHandles, uint flags,
            IntPtr env, string dir, ref StartupInfo si, out ProcessInformation pi);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        // tasks the previous request left not done (it asked a question, or stopped): this request may be the answer — they must not be lost
        static string StillOpen(Chat chat)
        {
            if (chat == null) return "";
            int me = chat.lines.FindLastIndex(x => x.kind == Kind.Me && !x.queued && !x.midRun);
            int pi = me < 0 ? -1 : chat.lines.FindLastIndex(me, x => x.kind == Kind.Plan);
            int prev = me <= 0 ? -1 : chat.lines.FindLastIndex(me - 1, x => x.kind == Kind.Me && !x.queued && !x.midRun);
            if (pi < 0 || pi < prev) return "";   // only the list of the request just before this one
            var left = chat.lines[pi].text.Split('\n').Where(x => x.Length > 0 && !x.StartsWith("completed|")).Select(x => x.Substring(x.IndexOf('|') + 1)).ToList();
            return left.Count == 0 ? "" : "Still open from before: " + string.Join("; ", left) + " — if still wanted, keep them in your `tasks` (drop what the person cancelled).\n";
        }

        /// The person's language, said outright each request: FlexLab's own notes around their words are in English (replay notes,
        /// hooks, facts), and on a long chat the agent drifted into answering a Russian speaker in English.
        static string Speak(string text)
        {
            text = Regex.Replace(text ?? "", @"\([^)]*before the end\)|`[^`]*`|\S+\.(cs|js|json|md|prefab|asset|unity|shader)\b", " ");
            int cyr = text.Count(c => c >= '\u0400' && c <= '\u04FF'), lat = text.Count(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z');
            if (cyr + lat < 3) return "";
            // a Russian request full of class and method names has more Latin letters than Cyrillic ones: a fifth of the letters is enough
            var lang = !(cyr > lat || cyr >= 8 && cyr * 5 >= cyr + lat) ? "English" : Regex.IsMatch(text, "[іїєґІЇЄҐ]") ? "Ukrainian" : "Russian";
            return $"The person writes in {lang}: everything you write to them (answers, questions, task names) is in {lang}, though FlexLab's notes are in English.\n";
        }

        static string Prompt(string text, List<string> files, Chat chat)
        {
            var scene = UnityEditor.SceneManagement.EditorSceneManager.GetActiveScene();
            var sw = Stopwatch.StartNew();
            var facts = ProjectFacts.Describe();
            double tFacts = sw.Elapsed.TotalSeconds;
            var around = ProjectFacts.Around(text) + AgentContext.For(chat?.id);   // per request: never part of the facts diffed between requests
            prepNote = $"facts {tFacts:0.0} s, around {sw.Elapsed.TotalSeconds - tFacts:0.0} s";
            var request = RequestChanges.TakeNote(chat?.id) + StillOpen(chat) + Speak(text) + "Request: " + (string.IsNullOrWhiteSpace(text) ? "look at the attached files." : SkillAsk(text) is var ask && ask != text ? ask : "the person's message above.") +
                (files.Count == 0 ? "" : "\n\nAttached (files: look with Read; pictures are screenshots or references; scene objects are what the person selected in Unity):\n" +
                    string.Join("\n", files.Select(f => "- " + AttachInfo(f) + (InMessage(f) ? "  (the picture is in the message)" : ""))));
            bool resumed = chat != null && !string.IsNullOrEmpty(chat.session) && chat.facts != null;
            var before = chat?.facts; if (chat != null) chat.facts = facts;
            if (resumed)
            {   // the same conversation: the setup and rules are in it already — only the state now and the facts that changed
                var changed = facts.Split('\n').Except(before.Split('\n')).Where(l => l.Trim().Length > 0).ToList();
                var gone = before.Split('\n').Except(facts.Split('\n')).Where(l => l.Trim().Length > 0 && !l.StartsWith("  ")).Take(10).ToList();
                if (gone.Count > 0 && changed.Count == 0) changed.Add("(none new)");
                if (gone.Count > 0) changed.AddRange(gone.Select(l => "no longer true: " + l.TrimStart('-', ' ')));
                return "(Same setup and rules as earlier in this conversation.)\n" +
                    $"Unity right now: {(EditorApplication.isPlaying ? "IN PLAY (the game is running)" : "Edit mode (not in Play)")}, open scene " +
                    $"{(scene.path.Length > 0 ? scene.path : "(untitled)")}{(GitBranch != null ? ", git branch " + GitBranch : "")}{(scene.isDirty ? " — it has unsaved edits (save it with yours, then say what `git diff --stat` shows — without a path: .unity files can't be read)" : "")}.\n" +
                    (changed.Count > 0 ? "Project facts that changed since the last request:\n" + string.Join("\n", changed) + "\n\n" : "") +
                    around + Board(chat) + request;
            }
            return
            "You are FlexLab AI, an AI agent working right from the open Unity editor of this game project. " +
            "New mechanics and systems: follow the project's own rules first, like a teammate (CLAUDE.md and the docs it points to); a new mechanic " +
            "lives in its own files — don't change other systems unless the request names them.\n" +
            $"Unity right now: {(EditorApplication.isPlaying ? "IN PLAY (the game is running)" : "Edit mode (not in Play)")}, open scene " +
            $"{(scene.path.Length > 0 ? scene.path : "(untitled)")}{(GitBranch != null ? ", git branch " + GitBranch : "")}{(scene.isDirty ? " — it has unsaved edits (save it with yours, then say what `git diff --stat` shows — without a path: .unity files can't be read)" : "")}.\n" +
            facts + ProjectFacts.RulesInline() + around +
            "Scene objects, assets and every check in the game go through the tool mcp__flexlab__run (the rules for it are in your instructions).\n" +
            "Work like a normal Claude Code. Tasks, questions and commits: as in your rules — the person sees your task list above the chat and answers a QUESTION with buttons.\n" +
            (FullAccess ? "You have this whole computer like a normal Claude Code: other programs (Blender, Maya, audio tools, ffmpeg…) through their " +
                "command line (e.g. Blender in the background: `/Applications/Blender.app/Contents/MacOS/Blender -b --python file.py`, export .fbx/.glb " +
                "into Assets/…, then AssetDatabase.ImportAsset + place it with flexlab run) or through your MCP servers; use subagents for big parallel work.\n" : "") +
            "Finish in the language of the request: what changed and where, and what the check showed.\n\n" +
            Board(chat) + request;
        }

        /// "/name rest" typed in the chat — use that skill (or slash command) of the person's Claude Code for the rest.
        static string SkillAsk(string text)
        {
            var m = Regex.Match(text.Trim(), @"^/([\w:.-]+)\s*(.*)$", RegexOptions.Singleline);
            return m.Success ? $"use the skill /{m.Groups[1].Value} (the Skill tool) for this: {(m.Groups[2].Value.Length > 0 ? m.Groups[2].Value : "follow it")}" : text;
        }

        /// Which rules a process started with: the package version and its AGENT.md's size and date.
        static string RulesStamp()
        {
            try
            {
                var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(LiveAgent).Assembly);
                var f = pkg != null ? new FileInfo(Path.Combine(pkg.resolvedPath, "AGENT.md")) : null;
                return pkg == null ? "" : pkg.version + (f != null && f.Exists ? "-" + f.Length + "-" + f.LastWriteTimeUtc.Ticks : "");
            }
            catch { return ""; }
        }

        /// AGENT.md of this package — the rules for agents, passed with every run.
        static string RulesFile()
        {
            try
            {
                var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(LiveAgent).Assembly);
                var f = pkg != null ? Path.Combine(pkg.resolvedPath, "AGENT.md") : null;
                if (f == null || !File.Exists(f)) return null;
                // the short core goes with every request; the details are a file inside the project the agent reads only when needed
                Directory.CreateDirectory(Dir);
                var more = Path.Combine(pkg.resolvedPath, "AGENT-MORE.md");
                var moreCopy = Path.GetFullPath(Path.Combine(Dir, "agent-more.md"));
                if (File.Exists(more)) File.Copy(more, moreCopy, true);
                var rules = Path.GetFullPath(Path.Combine(Dir, "agent-rules.md"));
                // from the rules themselves on (the top tells a person how to copy them — not for the agent)
                var all = File.ReadAllText(f); var at = all.IndexOf("\n## Talking to the person", StringComparison.Ordinal) + 1;
                File.WriteAllText(rules, (at > 0 ? all.Substring(at) : all) + (File.Exists(more) ? $"\n`AGENT-MORE.md` is at `{moreCopy}`.\n" : ""));
                return rules;
            }
            catch { return null; }
        }

        /// Keep the last 20 run logs (each can be MBs; the disk is small).
        static void CleanOldRuns()
        {
            try { foreach (var f in new DirectoryInfo(Dir).GetFiles("run-*.jsonl").OrderByDescending(f => f.LastWriteTime).Skip(20)) f.Delete(); } catch { }
            try { foreach (var f in new DirectoryInfo(Dir).GetFiles("in-*.jsonl").OrderByDescending(f => f.LastWriteTime).Skip(20)) f.Delete(); } catch { }
            try { foreach (var f in new DirectoryInfo(Dir).GetFiles("cfg-*.json").OrderByDescending(f => f.LastWriteTime).Skip(60)) f.Delete(); } catch { }
            try { foreach (var f in new DirectoryInfo(Dir).GetFiles("ctx-*.txt").OrderByDescending(f => f.LastWriteTime).Skip(30)) f.Delete(); } catch { }
        }

        /// Stop the open chat's agent (its work so far stays).
        public static void Stop() => Stop(BusyIn(Current) ? Current : RunChat);
        public static void Stop(Chat chat)
        {
            if (chat != null) AgentPermission.DenyAll(chat.id, "The person stopped this request.");
            var run = RunOf(chat);
            if (run == null || !run.working) return;
            if (run.stopping > 0 || !Alive(run)) { Kill(run); FinishTurn(run, "stopped"); return; }   // a second Stop, or no process: at once
            // interrupt the request, keep the process (the next request goes on with no restart); killed if it doesn't stop in 5 s
            SendJson(run, new JObject { ["type"] = "control_request", ["request_id"] = "stop-" + Guid.NewGuid().ToString("N").Substring(0, 8), ["request"] = new JObject { ["subtype"] = "interrupt" } });
            run.stopping = (float)EditorApplication.timeSinceStartup; run.now = "stopping"; SaveRuns(); Changed?.Invoke();
        }

        static void StopAll() { foreach (var r in Runs.Values.ToList()) Kill(r); Runs.Clear(); SaveRuns(); }

        // a chat's process and what it started (Claude Code and the input follower are children of the shell)
        static void Kill(Run run) { KillTree(run.pid); run.pid = 0; SaveRuns(); }
        static void KillTree(int pid)
        {
            if (pid <= 0) return;
            try
            {
                var psi = Application.platform == RuntimePlatform.WindowsEditor
                    ? new ProcessStartInfo("taskkill", $"/T /F /PID {pid}")
                    // its children and theirs (Claude Code runs in a subshell of the shell)
                    : new ProcessStartInfo("/bin/sh", $"-c \"for c in $(/usr/bin/pgrep -P {pid}); do /usr/bin/pkill -TERM -P $c; done; /usr/bin/pkill -TERM -P {pid}\"");
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                Process.Start(psi)?.WaitForExit(3000);
            }
            catch { }
            try { Process.GetProcessById(pid).Kill(); } catch { }
        }

        // Every agent FlexLab starts is noted with the Unity that started it. A crashed Unity, or a lost runs file (a Multiplayer Play Mode
        // clone shares this Library), left them running for days, eating memory: once a minute, any noted agent that no live chat of
        // this Unity holds, and whose own Unity is gone, is closed.
        static string PidsFile => Path.Combine(Dir, "pids.txt");
        static readonly int unityPid = Process.GetCurrentProcess().Id;
        static double nextSweep;
        /// Claude Code processes FlexLab AI's own chats run (not the person's own sessions).
        static void NotePid(int pid, long start) { try { File.AppendAllText(PidsFile, $"{pid} {unityPid} {start}\n"); } catch { } }
        static long StartOf(int pid) { try { return Process.GetProcessById(pid).StartTime.ToUniversalTime().Ticks; } catch { return 0; } }
        /// The process FlexLab started under this pid, still running: same start time (to 2 s) when it was noted, else (noted by an
        /// older FlexLab) a process of one of these names.
        static bool Ours(int pid, long start, params string[] names)
        {
            if (!Running(pid, start != 0 ? new string[0] : names)) return false;
            return start == 0 || Math.Abs(StartOf(pid) - start) < TimeSpan.TicksPerSecond * 2;
        }
        static bool Running(int pid, params string[] names)
        {
            try { var p = Process.GetProcessById(pid); return !p.HasExited && (names.Length == 0 || names.Any(n => p.ProcessName.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0)); }
            catch { return false; }
        }
        static void Sweep()
        {
            if (EditorApplication.timeSinceStartup < nextSweep) return;
            nextSweep = EditorApplication.timeSinceStartup + 60;
            try
            {
                if (!File.Exists(PidsFile)) return;
                var held = new HashSet<int>(Runs.Values.Select(r => r.pid));
                var keep = new List<string>();
                foreach (var line in File.ReadAllLines(PidsFile))
                {
                    var f = line.Split(' ');
                    if (f.Length < 2 || !int.TryParse(f[0], out var pid) || !int.TryParse(f[1], out var owner)) continue;
                    long start = f.Length > 2 && long.TryParse(f[2], out var st) ? st : 0;
                    if (!Ours(pid, start, "sh", "cmd", "claude")) continue;   // gone (or the number went to another program)
                    bool ownerAlive = owner == unityPid || Running(owner, "Unity");
                    if (start == 0 && !ownerAlive) continue;   // noted by an older FlexLab whose Unity is gone: maybe a stranger now (a reboot) — left alone
                    if (held.Contains(pid) || owner != unityPid && ownerAlive) { keep.Add(line); continue; }   // a chat's, or another live Unity's
                    KillTree(pid);
                }
                File.WriteAllLines(PidsFile, keep);
            }
            catch { }
        }

        const string ExitLine = "{\"type\":\"flexlab_exit\"}";   // written after Claude Code exits (see Start)

        // a raw error of Claude Code in words the person can act on
        static string Explain(string raw)
        {
            if (Regex.IsMatch(raw ?? "", @"/login|not logged in|log in|Invalid API key|OAuth|authenticat", RegexOptions.IgnoreCase))
                return "Claude Code isn't signed in on this computer. Open a terminal, run `claude`, sign in (/login), then send the request again.";
            return Short(raw);
        }

        // drop a run from the list — only if it is still that chat's run (a new one may have taken its place)
        static void Forget(Run run) { if (Runs.TryGetValue(run.chat, out var r) && r == run) Runs.Remove(run.chat); }

        /// At a request's end: Play is to stop — FlexLab AI entered it, or it stands paused (after its checks, or FlexLab's "caught"
        /// recording paused it) — unless another agent (FlexLab MCP from the Claude app, VS Code…) checks in it now or did a moment ago.
        // the request is done: Play is left once no agent's turn runs on Unity (another agent's check in this Play, a CLI run) — within a minute
        static void LeaveWhenFree()
        {
            var until = EditorApplication.timeSinceStartup + 60;
            EditorApplication.CallbackFunction tick = null;
            tick = () =>
            {
                if (!EditorApplication.isPlaying || Busy || EditorApplication.timeSinceStartup > until) { EditorApplication.update -= tick; return; }
                if (AgentMcp.CheckBusy) return;
                EditorApplication.update -= tick;
                if (LeavePlay()) TypingHold.When(() => { if (EditorApplication.isPlaying && !Busy && LeavePlay()) { EditorApplication.isPaused = false; EditorApplication.ExitPlaymode(); } });
            };
            EditorApplication.update += tick;
        }

        static bool LeavePlay() => (SessionState.GetBool(AgentPlay.AgentPlayKey, false) || EditorApplication.isPaused) &&
            !AgentMcp.CheckBusy && (DateTime.UtcNow - AgentMcp.LastOutsideCheck).TotalSeconds > 120;

        // Windows, once per Unity session: what FlexLab AI's chats of an earlier FlexLab or an earlier Unity left running — a feed,
        // Claude Code, a chat's tools relay whose chat shell is gone — still holds copies of Unity's handles from back then (the
        // game's ports: "port in use" on every Play). A chat's process (its command line names this project's agent folder, or
        // FlexLab's relay with a chat's address) that no live Unity and no chat this Unity holds stands above is ended; nobody has
        // to look for it. Relays of the person's own Claude app or terminal carry no chat in their address: left alone. The dictation browser
        // an older FlexLab started inherited them too: it's ended, and starts again clean when it's needed.
        [InitializeOnLoadMethod] static void EndLeftoversOnce()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor || Application.isBatchMode) return;
            var key = "FlexLab.Live.LeftoversEnded";
            if (SessionState.GetString(key, "") == FlexUpdate.Version) return;
            SessionState.SetString(key, FlexUpdate.Version);
            EditorApplication.delayCall += () =>
            {
                var keep = string.Join(",", Runs.Values.Where(r => r.clean && r.pid > 0).Select(r => r.pid));
                var dir = Path.GetFullPath(Path.Combine("Library", "FlexLabLive")); var agent = Path.GetFullPath(Dir);
                var script = Path.Combine(Path.GetFullPath(Dir), "end-leftovers.ps1");
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(script));
                        File.WriteAllText(script, @"param([string]$dir, [string]$agent, [string]$keep)
$keep = @($keep -split ',' | Where-Object { $_ } | ForEach-Object { [int]$_ })
$all = @(Get-CimInstance Win32_Process)
$byId = @{}; foreach ($p in $all) { $byId[[int]$p.ProcessId] = $p }
foreach ($p in $all) {
  $c = $p.CommandLine
  if (-not $c -or $p.ProcessId -eq $PID) { continue }
  $chat = $c.IndexOf($agent, [StringComparison]::OrdinalIgnoreCase) -ge 0 -or ($c.IndexOf($dir, [StringComparison]::OrdinalIgnoreCase) -ge 0 -and $c.Contains('?chat='))
  if (-not $chat) { continue }
  $q = $p; $held = $false; $n = 0
  while ($q -and $n -lt 40) {
    if ($keep -contains [int]$q.ProcessId -or $q.Name -ieq 'Unity.exe') { $held = $true; break }
    $q = $byId[[int]$q.ParentProcessId]; $n++
  }
  if (-not $held) { Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue; ""ended $($p.ProcessId) $($p.Name)"" }
}", new UTF8Encoding(true));
                        var psi = new ProcessStartInfo("powershell", $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -dir \"{dir}\" -agent \"{agent}\" -keep \"{keep}\"")
                            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                        using var p = Process.Start(psi);
                        var said = p.StandardOutput.ReadToEnd(); p.WaitForExit(30000);
                        if (said.Trim().Length > 0) FlexLog.Log("[live] FlexLab AI: ended processes earlier chats left running (they held Unity's ports):\n" + said.Trim());
                    }
                    catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI: couldn't look for processes earlier chats left: " + e.Message); }
                    FlexDictation.EndOldBrowser();
                });
            };
        }

        static bool Alive(Run run)
        {
            if (run.pid == 0) return false;
            try { return !Process.GetProcessById(run.pid).HasExited; } catch { return false; }
        }

        // What the person wrote goes to the run as the message itself: the Claude app shows that conversation as it is.
        // FlexLab's context for it (Unity's state, the project's facts, the rules on a first message) is not part of it: it reaches the
        // agent through the run's UserPromptSubmit hooks (additionalContext), from ctx-<run>.txt, a part of up to 9,000 characters per hook.
        const int CtxPart = 9000, CtxParts = 8;
        static string CtxFile(string run) => Path.Combine(Dir, $"ctx-{run}.txt");
        static bool SendAsk(Run run, string text, List<string> files, Chat chat, bool raw)
        {
            if (raw) return Send(run, text);
            if (AgentMcp.HookCommand() == null) return Send(run, Prompt(text, files, chat), files);   // no hooks for this run: as one message, as before
            var ctx = "(FlexLab AI's context for the person's message above: from the Unity editor, the person doesn't see it.)\n" + Prompt(text, files, chat);
            try { File.WriteAllText(CtxFile(Path.GetFileNameWithoutExtension(run.inFile).Substring(3)), ctx, new UTF8Encoding(false)); }
            catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI: the context goes with the message: " + e.Message); return Send(run, ctx, files); }
            return Send(run, string.IsNullOrWhiteSpace(text) ? "look at the attached files" : text, files);
        }
        /// For the hook (AgentMcp): part `i` of run `run`'s context for its latest message; null when there's no such part.
        static readonly Dictionary<string, (DateTime wt, DateTime first)> ctxServed = new();
        public static string ContextPart(string run, int i)
        {
            if (run.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || run.Contains("..")) return null;
            // one message's context goes with that message only: a later prompt in the same process (another session's message, a
            // notice) would otherwise get the last request's whole context again
            DateTime wt; try { wt = File.GetLastWriteTimeUtc(CtxFile(run)); } catch { return null; }
            lock (ctxServed)
            {
                if (ctxServed.TryGetValue(run, out var sv) && sv.wt == wt) { if ((DateTime.UtcNow - sv.first).TotalSeconds > 10) return null; }
                else ctxServed[run] = (wt, DateTime.UtcNow);
            }
            string ctx; try { ctx = File.ReadAllText(CtxFile(run)); } catch { return null; }
            var parts = new List<string>(); var sb = new StringBuilder();
            foreach (var line in ctx.Split('\n'))
            {
                var l = line;
                while (l.Length > CtxPart) { if (sb.Length > 0) { parts.Add(sb.ToString()); sb.Clear(); } parts.Add(l.Substring(0, CtxPart)); l = l.Substring(CtxPart); }
                if (sb.Length + l.Length + 1 > CtxPart) { parts.Add(sb.ToString()); sb.Clear(); }
                sb.Append(l).Append('\n');
            }
            if (sb.Length > 0) parts.Add(sb.ToString());
            if (parts.Count > CtxParts)
            {   // more than the hooks carry: the rest waits in a file the agent reads first
                var rest = Path.GetFullPath(Path.Combine(Dir, $"ctx-{run}-rest.txt"));
                try { File.WriteAllText(rest, string.Concat(parts.Skip(CtxParts - 1)), new UTF8Encoding(false)); } catch { }
                parts = parts.Take(CtxParts - 1).Append("The rest of this context is in " + rest + ": read it before anything else.").ToList();
            }
            if (i < 0 || i >= parts.Count) return null;
            return (parts.Count > 1 ? $"[FlexLab AI's context, part {i + 1} of {parts.Count}: read the parts in their order]\n" : "") + parts[i];
        }

        // one message into a chat's process: a line of stream-json appended to the file it follows
        static bool Send(Run run, string text) { SentOwn(text); return run != null && SendJson(run, new JObject { ["type"] = "user", ["message"] = new JObject { ["role"] = "user", ["content"] = text } }); }
        /// The attached pictures go in the message itself, before its text, as in the Claude app: the conversation shows them there
        /// too (Open in Claude), and the model sees them without reading the files. Other attachments stay in the context.
        static bool Send(Run run, string text, List<string> files)
        {
            var pics = (files ?? new List<string>()).Where(InMessage).Take(20).ToList();
            if (pics.Count == 0) return Send(run, text);
            var content = new JArray();
            foreach (var f in pics)
                try { content.Add(new JObject { ["type"] = "image", ["source"] = new JObject { ["type"] = "base64", ["media_type"] = Mime(f), ["data"] = Convert.ToBase64String(File.ReadAllBytes(f)) } }); }
                catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI: a picture stays out of the message: " + e.Message); }
            content.Add(new JObject { ["type"] = "text", ["text"] = text });
            SentOwn(text);   // the check before a message sees its text only
            return SendJson(run, new JObject { ["type"] = "user", ["message"] = new JObject { ["role"] = "user", ["content"] = content } });
        }
        static readonly Dictionary<string, string> PicTypes = new(StringComparer.OrdinalIgnoreCase) { [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp" };
        static string Mime(string f) => PicTypes[Path.GetExtension(f)];
        /// A picture the model takes in a message: a kind it reads, under its size limit (bigger ones are read from the file)
        internal static bool InMessage(string f)
        {
            try { return !IsObjectRef(f) && !ScenePins.IsRef(f) && PicTypes.ContainsKey(Path.GetExtension(f)) && File.Exists(f) && new FileInfo(f).Length <= 3_500_000; }
            catch { return false; }
        }
        static bool SendJson(Run run, JObject msg)
        {
            // plain ASCII (\uXXXX for the rest): PowerShell's pipe on Windows re-encodes text, Russian and "—" would arrive garbled
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(msg, new Newtonsoft.Json.JsonSerializerSettings { StringEscapeHandling = Newtonsoft.Json.StringEscapeHandling.EscapeNonAscii });
            try { File.AppendAllText(run.inFile, json + "\n", new UTF8Encoding(false)); return true; }
            catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI: couldn't send the message: " + e.Message); return false; }
        }

        /// Text of queued messages that never went out (the run was stopped) — the window puts it back into the input.
        public static string Unsent;
        /// The attachments of a message taken back for editing — the window puts them back with its text.
        public static List<string> UnsentFiles;

        /// For the file-edit hook: which chat a Claude Code session belongs to, and which other working chat holds a file (with its task).
        public static (string me, string other, string task) Owners(string session, string file)
        {
            var me = All.Values.FirstOrDefault(c => c.session == session && Runs.ContainsKey(c.id))?.id;
            foreach (var r in Runs.Values.Where(r => r.working && r.chat != me))
                if (AgentMcp.FilesOf(r.chat).Contains(file) && All.TryGetValue(r.chat, out var c))
                    return (me, r.chat, c.Title);
            // a teammate's FlexLab AI in the room (same project paths on their machine)
            var rel = ProjectPath(file);
            foreach (var (who, f) in LiveSession.TeamAgentFiles())
                if (f == rel) return (me, "team:" + who, who);
            return (me, null, null);
        }

        static string ProjectPath(string full)
        {
            var root = Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
            var f = full.Replace('\\', '/');
            return f.StartsWith(root) ? f.Substring(root.Length) : f;
        }

        /// A teammate's FlexLab AI let go of files: chats waiting for them go on.
        public static void TeamFilesChanged()
        {
            var held = LiveSession.TeamAgentFiles().Select(x => x.file).ToHashSet();
            foreach (var w in waiting.Where(w => w.Value.holder.StartsWith("team:") && !held.Contains(ProjectPath(w.Value.file))).ToList())
            {
                waiting[w.Key] = ("", w.Value.file);   // its holder is gone: free
                ResumeIfFree(w.Key);
            }
        }

        // other chats at work now (here and teammates' in the room) and the files they are changing — so a new request plans around them
        static string Board(Chat chat)
        {
            var others = Runs.Values.Where(r => r.working && r.chat != chat?.id && All.ContainsKey(r.chat)).ToList();
            var team = LiveSession.TeamAgentFiles().ToList();
            if (others.Count == 0 && team.Count == 0) return "";
            return "Other FlexLab AI agents are working in this project right now — don't change their files or scene objects; if your task needs one, do the rest first or say so:\n" +
                string.Join("\n", others.Select(r => $"- chat “{All[r.chat].Title}”: " + (AgentMcp.FilesOf(r.chat) is var f && f.Length > 0 ? "changing " + string.Join(", ", f.Select(x => Path.GetFileName(x))) : "no files changed yet")
                    + (AgentMcp.ObjectsOf(r.chat) is var ob && ob.Length > 0 ? "; scene objects " + string.Join(", ", ob) : ""))
                    .Concat(team.GroupBy(t => t.who).Select(g => $"- {g.Key}'s FlexLab AI (teammate in the room): changing " + string.Join(", ", g.Select(t => FlexSystem.FileName(t.file)))))) + "\n\n";
        }

        // a chat refused a file another chat holds: it is continued as soon as that chat finishes
        static readonly Dictionary<string, (string holder, string file)> waiting = new();
        public static void WaitFor(string chat, string holder, string file) => waiting[chat] = (holder, file);
        public static string[] WorkingChats() => Runs.Values.Where(r => r.working).Select(r => r.chat).ToArray();
        public static bool Working(string chat) => chat != null && Runs.TryGetValue(chat, out var r) && r.working;
        public static string TitleOf(string chat) => chat != null && All.TryGetValue(chat, out var c) ? c.Title : "another chat";

        static void ResumeIfFree(string chatId)
        {
            if (!waiting.TryGetValue(chatId, out var w) || !All.TryGetValue(chatId, out var chat) || BusyIn(chat)) return;
            if (AgentMcp.FilesOf(w.holder).Contains(w.file)) return;   // the other chat's write on that file isn't done yet: in a moment
            if (Working(w.holder) && AgentMcp.ObjectsOf(w.holder).Contains(w.file)) return;   // a scene object: free when that chat's request ends
            if (w.holder.StartsWith("team:") && LiveSession.TeamAgentFiles().Any(t => t.file == ProjectPath(w.file))) return;   // a teammate still has it
            waiting.Remove(chatId);
            var holderTitle = All.TryGetValue(w.holder, out var hc) ? hc.Title : w.holder.StartsWith("team:") ? w.holder.Substring(5) + "'s FlexLab AI" : "the other agent";
            Add(chat, Kind.Step, $"continues: {Path.GetFileName(w.file)} is free now");
            Start(chat, $"(FlexLab:) {Path.GetFileName(w.file)} is free now — “{holderTitle}” finished. Read it again (it has that chat's changes) and apply the change you prepared on top of them, then check.", new List<string>());
        }

        // the end of one request in a chat (its process may stay for the next one)
        static void FinishTurn(Run run, string error, bool read = true)
        {
            if (read) ReadNew(run);
            AgentMcp.Release(run.chat);   // its files are free for the other chats
            if (All.TryGetValue(run.chat, out var doneChat)) doneChat.doneAt = DateTime.Now.Ticks;
            if (!Runs.Values.Any(r => r.working && r != run)) AgentGate.Release();   // Unity's refresh, held while the project didn't compile
            All.TryGetValue(run.chat, out var chat);
            try { var (_, req, _) = RequestOf(null, run.chat); RequestChanges.End(req); } catch (Exception e) { FlexLog.LogWarning("[flexlab] request changes: " + e.Message); }
            run.working = false;
            // the request is done: the game stops for good (no paused game left loading the machine) — the Play FlexLab AI entered for
            // its checks, and a Play left paused (its checks pause the game after them); only a game the person is playing (running) stays
            if (EditorApplication.isPlaying && !Runs.Values.Any(r => r.working && r != run)) LeaveWhenFree(); run.now = null; run.idleSince = (float)EditorApplication.timeSinceStartup;
            // away from Unity: a notice that it finished (a question or a permission has its own notice)
            if (chat != null && error != "stopped" && !UnityEditorInternal.InternalEditorUtility.isApplicationActive && !ChatPage.InFront)
            {
                var ans = chat.lines.LastOrDefault(x => x.kind == Kind.Ai)?.text ?? "";
                if (LiveAgentWindow.AsksQuestion(ans) == false) LiveAgentWindow.NotifyText(chat, error != null ? "stopped with an error" : "done — " + ans.Split('\n').FirstOrDefault(x => x.Trim().Length > 0)?.Trim());
            }
            if (error != null) { if (error == "stopped" || !FailedAtOnce(chat, "Failed: " + error)) Add(chat, Kind.Error, error == "stopped" ? "Stopped. What was done before stays (Ctrl+Z or Restore from autosave in FlexLab)." : "Failed: " + error); }
            else if (!run.gotResult && !FailedAtOnce(chat, "Claude Code returned nothing. " + Explain(run.lastRaw))) Add(chat, Kind.Error, "Claude Code returned nothing. " + Explain(run.lastRaw));
            run.gotResult = false; run.answeredEarly = false; run.lastRaw = null; run.stopping = 0; run.thinkTok = 0; run.partial = null;
            if (run.pid == 0) Forget(run);
            SaveRuns();
            limitsAt = -999;   // a run used some of the limit — show the new numbers
            try { AfterOwnTurn(chat); } catch (Exception e) { FlexLog.LogWarning("[flexlab] the Claude app's side: " + e.Message); }
            if (chat != null) Save(chat);
            if (!UnityEditorInternal.InternalEditorUtility.isApplicationActive && !ChatPage.InFront) EditorApplication.Beep();   // done while you were elsewhere (FlexLab AI's own window in front isn't elsewhere)
            // chats waiting for this one's files go on now; this chat, if it waited and its holder is done, goes on too (at once)
            foreach (var w in waiting.Where(w => w.Value.holder == run.chat || w.Key == run.chat).ToList()) ResumeIfFree(w.Key);
            try { Report(chat, error); } catch (Exception e) { FlexLog.LogWarning("[flexlab] sub-chat report: " + e.Message); }
            Changed?.Invoke();
        }

        const float IdleKeep = 600;   // an unused chat's process goes after 10 minutes (the conversation goes on later with --resume)
        static double nextTick;
        static void Tick()
        {
            Sweep();
            ApplyInfo();
            CheckHeld();
            CheckRedate();
            if (Runs.Count == 0) return;
            var now = EditorApplication.timeSinceStartup;
            if (now < nextTick) return;
            // 5 times a second is plenty — the game keeps its frames; while an answer streams, 12 times (the text flows, not jumps)
            nextTick = now + (Runs.Values.Any(r => r.partial != null) ? 0.08 : 0.2);
            foreach (var w in waiting.ToList()) ResumeIfFree(w.Key);   // a waiting chat goes on as soon as the other's short lease on its file ends
            foreach (var run in Runs.Values.ToList())
            {
                ReadNew(run);
                bool alive = Alive(run);
                if (!alive) { run.pid = 0; if (run.working) FinishTurn(run, null); else { Forget(run); SaveRuns(); } continue; }
                if (run.working && run.stopping > 0 && now - run.stopping > 5) { Kill(run); FinishTurn(run, "stopped"); }
                else if (run.working && now - run.startedAt > 1800) Stop(All.TryGetValue(run.chat, out var c) ? c : null);
                else if (!run.working && now - run.idleSince > IdleKeep) { Kill(run); Forget(run); SaveRuns(); }
            }
        }

        static void ReadNew(Run run)
        {
            var f = run.outFile;
            if (string.IsNullOrEmpty(f) || !File.Exists(f)) return;
            byte[] bytes;
            try
            {
                using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length <= run.readPos) return;
                fs.Seek(run.readPos, SeekOrigin.Begin);   // only what was added since last time (readPos counts bytes)
                bytes = new byte[fs.Length - run.readPos]; int n = 0;
                while (n < bytes.Length) { int r = fs.Read(bytes, n, bytes.Length - n); if (r <= 0) break; n += r; }
                if (n < bytes.Length) Array.Resize(ref bytes, n);
            }
            catch { return; }
            var end = Array.LastIndexOf(bytes, (byte)'\n');
            if (end < 0) return;
            run.readPos += end + 1;
            foreach (var line in Encoding.UTF8.GetString(bytes, 0, end).Split('\n')) OnLine(run, line.Trim());
            SaveRuns();
        }

        /// What a chat kept of its talk, for a new conversation that replaces a deleted one: the person's messages and the agent's
        /// answers before `upTo`, the latest ones first in line for the room there is, each shortened.
        static string Digest(Chat chat, Line upTo)
        {
            const int Room = 8000, Each = 700;
            var parts = new List<string>(); int used = 0;
            for (int i = chat.lines.IndexOf(upTo) - 1; i >= 0 && used < Room; i--)
            {
                var l = chat.lines[i];
                if (l.kind != Kind.Me && l.kind != Kind.Ai || l.queued || string.IsNullOrWhiteSpace(l.text)) continue;
                var t = l.text.Trim(); if (t.Length > Each) t = t.Substring(0, Each) + " …";
                parts.Add((l.kind == Kind.Me ? "Person: " : "You: ") + t); used += t.Length;
            }
            if (parts.Count == 0) return "";
            parts.Reverse();
            return "[The earlier conversation of this chat was deleted, so you don't remember it. What the chat kept of it — the person's messages and your answers, shortened, oldest first. The project's files are as that work left them.]\n"
                 + string.Join("\n", parts) + "\n[End of what was kept. The person's message now:]\n";
        }

        static void OnLine(Run run, string line)
        {
            if (line.Length == 0) return;
            if (!line.StartsWith("{")) { run.lastRaw = line; return; }
            JObject ev; try { ev = JObject.Parse(line); } catch { return; }
            All.TryGetValue(run.chat, out var chat);
            if ((string)ev["type"] == "flexlab_exit")
            {   // Claude Code exited (an error, an old version, a crash): end the request now with what it said
                var said = run.lastRaw; bool working = run.working;
                Kill(run);
                if (!working) { Forget(run); SaveRuns(); return; }
                if (chat != null && !string.IsNullOrEmpty(chat.session) && (run.lostSession || Regex.IsMatch(said ?? "", "No conversation found", RegexOptions.IgnoreCase)))
                {   // the earlier conversation is gone (deleted in the Claude app, cleaned up, project moved): the same request in a new
                    // one, which gets what this chat itself kept of the talk
                    chat.session = null; run.working = false; Forget(run); SaveRuns();
                    var last = chat.lines.FindLast(x => x.kind == Kind.Me && !x.queued);
                    Add(chat, Kind.Step, "the earlier conversation was deleted — continuing in a new one with a summary of this chat");
                    if (last != null) { Start(chat, Digest(chat, last) + last.text, new List<string>(last.files ?? new List<string>())); return; }
                }
                FinishTurn(run, null, read: false);
                return;
            }
            if ((string)ev["session_id"] is string sid && sid.Length > 0 && chat != null) chat.session = sid;
            if ((string)ev["type"] == "stream_event")
            {   // the answer as it is written (--include-partial-messages): shown live, replaced by the whole message when it comes
                if (!run.working || ev["event"] is not JObject se) return;
                switch ((string)se["type"])
                {
                    case "message_start": run.msgTok = 0; break;
                    case "content_block_start": if ((string)se["content_block"]?["type"] == "text") run.partial = ""; break;
                    case "content_block_delta":
                        if ((string)se["delta"]?["type"] == "text_delta" && run.partial != null) { run.partial += (string)se["delta"]["text"]; Changed?.Invoke(); }
                        break;
                    case "message_delta": if ((int?)se["usage"]?["output_tokens"] is int ot) run.msgTok = ot; break;
                    case "message_stop": run.outTok += run.msgTok; run.msgTok = 0; break;
                }
                return;
            }
            if ((string)ev["type"] == "system" && (string)ev["subtype"] == "compact_boundary" && chat != null && (int?)ev["compact_metadata"]?["post_tokens"] is int post)
            {   // compacted (the person's Compact, or Claude Code when the window filled): the meter shows the new size
                var pre = (int?)ev["compact_metadata"]?["pre_tokens"] ?? chat.ctx;
                chat.ctx = post; Add(chat, Kind.Done, $"Compacted: {pre / 1000}K → {post / 1000}K tokens"); Save(chat); Changed?.Invoke();
            }
            if ((string)ev["type"] == "system" && (string)ev["subtype"] == "api_retry")
            {   // Claude's servers don't answer: say so instead of a "thinks" that never moves
                int at = (int?)ev["attempt"] ?? 1, max = (int?)ev["max_retries"] ?? 10; var st = (string)ev["error_status"];
                run.now = $"no answer from Claude{(st != null ? " (" + st + ")" : "")} — trying again, {at} of {max}";
                Changed?.Invoke(); return;
            }
            if ((string)ev["type"] == "system" && (string)ev["subtype"] == "background_tasks_changed" && ev["tasks"] is JArray bg)
            {
                run.helpers = bg.Count;
                if (chat != null && bg.Count > 0) run.now = bg.Count == 1 ? "a helper works on its part" : $"{bg.Count} helpers work on their parts";
                Changed?.Invoke();
            }
            if ((string)ev["type"] == "system" && (string)ev["subtype"] == "thinking_tokens")
            {   // a long think shows that it thinks and how much
                run.thinkTok = (int?)ev["estimated_tokens"] ?? run.thinkTok;
                if (run.working && run.stopping == 0) { run.now = run.thinkTok >= 1000 ? $"thinks · {run.thinkTok / 1000f:0.#}k tokens" : "thinks"; Changed?.Invoke(); }
                return;
            }
            if ((string)ev["type"] == "tool_progress" && (bool?)ev["heartbeat"] == true && (string)ev["tool_name"] is string hk &&
                Regex.IsMatch(hk, "^(UserPromptSubmit|PreToolUse|PostToolUse|Stop|SubagentStop|SessionStart|Notification)$"))
            {   // a hook that takes long: say so instead of "Thinking" with a clock running
                if (run.working && run.stopping == 0) { run.now = $"waits for Claude Code's {hk} hook — {(int?)ev["elapsed_time_seconds"] ?? 0} s"; Changed?.Invoke(); }
                return;
            }
            if ((string)ev["type"] == "system" && (string)ev["subtype"] == "task_summary" && (string)ev["detail"] is string detail && detail.Length > 0 && chat != null && run.working
                && !Regex.IsMatch(detail, @"\bcalls? so far\b|in progress:|tool calls|no reply yet", RegexOptions.IgnoreCase))   // counters ("3 Bash, 2 Read calls so far") say nothing
            {   // Claude Code's own short line on what it is doing now
                Add(chat, Kind.Step, char.ToLowerInvariant(detail[0]) + detail.Substring(1)); return;
            }
            if ((string)ev["type"] == "system" && (string)ev["subtype"] == "init" && ev["skills"] is JArray sk)
                try { File.WriteAllLines(SkillsFile, sk.Select(x => x.Type == JTokenType.String ? (string)x : (string)x["name"]).Where(x => !string.IsNullOrEmpty(x))); skills = null; } catch { }
            switch ((string)ev["type"])
            {
                case "assistant":
                    if (!run.working && run.helpers == 0 && Alive(run))
                    {   // it goes on after its answer (a message that came in at the end): working again
                        run.working = true; run.startedAt = (float)EditorApplication.timeSinceStartup;
                    }
                    if (run.endSeen) run.endSeen = run.stopPassed = false;   // it goes on after an answer the Stop hook sent back
                    run.thinkTok = 0;
                    if (chat != null && ev["message"]?["usage"] is JObject u)
                    {
                        int used = ((int?)u["input_tokens"] ?? 0) + ((int?)u["cache_creation_input_tokens"] ?? 0) + ((int?)u["cache_read_input_tokens"] ?? 0);
                        if (used > 0) chat.ctx = used;
                    }
                    foreach (var b in ev["message"]?["content"] as JArray ?? new JArray())
                    {
                        if ((string)b["type"] == "tool_use" && chat != null &&
                            ((string)b["name"] == "TodoWrite" && b["input"]?["todos"] is JArray || (string)b["name"] == "mcp__flexlab__tasks" && b["input"]?["tasks"] is JArray))
                        {   // the plan, like in Claude Code: one checklist per request, updated in place; pinned above the chat while
                            // something is left; each task it finishes is said in the chat ("Finished: …")
                            var todos = (b["input"]["todos"] ?? b["input"]["tasks"]) as JArray;
                            ApplyPlan(run, chat, todos);
                        }
                        else if ((string)b["type"] == "tool_use")
                        {
                            var tool = (string)b["name"]; var input = b["input"] as JObject;
                            var s = Describe(tool, input); run.now = s;
                            if (chat != null) planSteps[chat.id] = (planSteps.TryGetValue(chat.id, out var ps) ? ps : 0) + 1;
                            if (Add(chat, Kind.Step, s) is Line step)
                            {
                                step.tool = tool; step.toolId = (string)b["id"]; step.detail = Clip(StepDetail(tool, input));
                                if (tool == "Read") AddShot(step, (string)input?["file_path"]);   // a picture it looks at shows in the chat too
                                Save(chat);
                            }
                        }
                        else if ((string)b["type"] == "text" && ((string)b["text"])?.Trim().Length > 0)
                        {   // its own words, in full and in place between its steps (like Claude Code); the answer at the end is the last of them
                            run.partial = null;
                            var said = ((string)b["text"]).Trim();
                            run.now = Short(Plain(said.Split('\n')[0]), 60);
                            if ((string)ev["message"]?["stop_reason"] != "end_turn" && chat != null) Add(chat, Kind.Ai, said);
                        }
                    }
                    // the final answer: shown now — the result line comes 2–3 s later with the same text
                    if ((string)ev["message"]?["stop_reason"] == "end_turn" && chat != null)
                    {
                        var answer = string.Join("\n", (ev["message"]?["content"] as JArray ?? new JArray()).Where(b => (string)b["type"] == "text").Select(b => (string)b["text"])).Trim();
                        if (answer.Length > 0) { Add(chat, Kind.Ai, answer); run.answeredEarly = true; }
                        if (run.helpers == 0 && run.stopping == 0)
                        {   // the request is done: no need to wait 2–3 s for the result line (its numbers are read when it comes) —
                            // with hooks, once FlexLab's Stop hook has let it end (StopPassed), which may come before or after this line
                            run.endSeen = true;
                            if (!run.hooks || run.stopPassed) { EndAtAnswer(run, chat); return; }
                        }
                    }
                    Changed?.Invoke();
                    break;
                case "user":
                    // a step's result (a check's: what it measured and its pictures) goes onto its step
                    foreach (var c in ev["message"]?["content"] as JArray ?? new JArray())
                        if ((string)c["type"] == "tool_result" && chat != null) StepResult(chat, (string)c["tool_use_id"], c["content"], (bool?)c["is_error"] == true);
                    break;
                case "prompt_suggestion":
                    // Claude Code's guess at the next request (comes a second or two after the turn): grey in the empty input
                    if (!run.working && AgentSuggest.Got(run.chat, (string)ev["suggestion"])) { SendJson(run, AgentSuggest.CostRequest()); Changed?.Invoke(); }
                    break;
                case "control_response":
                    if (AgentSuggest.CostAnswer(run.chat, ev)) Changed?.Invoke();
                    break;
                case "result":
                    AgentSuggest.Result(run.chat, ev);
                    if (chat != null && ev["modelUsage"] is JObject mu0)
                        foreach (var kv in mu0) if ((int?)kv.Value?["contextWindow"] is int cw0 && cw0 > 0) { chat.ctxMax = cw0; EditorPrefs.SetInt("FlexLab.Live.CtxWindow." + Model, cw0); }
                    if (!run.working) break;   // the request was finished at its answer, or a background helper's own result after it
                    // the conversation to go on with was deleted: Claude Code says so in the result's errors and exits — the request is
                    // sent again in a new conversation when it has (flexlab_exit above), not ended here as "Not sent"
                    if ((bool?)ev["is_error"] == true && chat != null && !string.IsNullOrEmpty(chat.session)
                        && Regex.IsMatch(((string)ev["result"] ?? "") + " " + string.Join(" ", (ev["errors"] as JArray)?.Select(x => x.ToString()) ?? new string[0]) + " " + run.lastRaw, "No conversation found", RegexOptions.IgnoreCase))
                    { run.lostSession = true; break; }
                    if (run.stopping > 0) { FinishTurn(run, "stopped", read: false); break; }   // interrupted by Stop: the process waits for the next request
                    if (run.helpers > 0)
                    {   // the agent paused for its helpers (or its own background waits): it goes on (puts the parts together, checks) when they are done
                        run.answeredEarly = false; run.now = run.helpers == 1 ? "waits for its helper" : $"waits for its {run.helpers} helpers";
                        Add(chat, Kind.Step, run.now);
                        // while it only waits it changes no file: its files are free for the other chats (else two waiting chats hold each other)
                        AgentMcp.Release(run.chat);
                        foreach (var w in waiting.Where(w => w.Value.holder == run.chat).ToList()) ResumeIfFree(w.Key);
                        Changed?.Invoke();
                        break;
                    }
                    run.gotResult = true;
                    if (chat != null && ev["modelUsage"] is JObject mu)
                        foreach (var kv in mu) if ((int?)kv.Value?["contextWindow"] is int cw && cw > 0) { chat.ctxMax = cw; EditorPrefs.SetInt("FlexLab.Live.CtxWindow." + Model, cw); }
                    var text = (string)ev["result"]; bool refused = false;
                    if ((bool?)ev["is_error"] == true)
                    {
                        if ((text ?? "").IndexOf("conversation", StringComparison.OrdinalIgnoreCase) >= 0 && chat != null) chat.session = null;
                        if (Model.StartsWith("claude-") && Regex.IsMatch(text ?? "", "model", RegexOptions.IgnoreCase))
                        {   // an old model the subscription no longer gives — out of the menu, back to Auto
                            EditorPrefs.SetString("FlexLab.Live.ModelsSeen", string.Join(",", EditorPrefs.GetString("FlexLab.Live.ModelsSeen", "").Split(',').Where(x => x != Model)));
                            Model = "auto";
                        }
                        var why = "Claude Code returned an error: " + Explain(text ?? (string)ev["subtype"]);
                        // a refusal (sign-in, limit, model) comes as an answer with its text first: that answer is the error, not a reply
                        if (chat != null && chat.lines.FindLastIndex(x => x.kind == Kind.Me && !x.queued && !x.midRun) is int me && me >= 0
                            && chat.lines.Skip(me + 1).All(x => x.kind == Kind.Ai && (x.text ?? "").Trim() == (text ?? "").Trim()))
                            chat.lines.RemoveRange(me + 1, chat.lines.Count - me - 1);
                        if (FailedAtOnce(chat, why)) refused = true; else Add(chat, Kind.Error, why);
                    }
                    else if (!run.answeredEarly && !SaidAlready(chat, text)) Add(chat, Kind.Ai, string.IsNullOrWhiteSpace(text) ? "Done." : text.Trim());
                    var secs = EditorApplication.timeSinceStartup - run.startedAt;
                    if (secs > 0 && !refused) Add(chat, Kind.Done, secs < 60 ? $"{secs:0} s" : $"{(int)secs / 60} min {(int)secs % 60} s");
                    FinishTurn(run, null, read: false);   // this request is done; the process waits for the next one
                    break;
            }
        }

        static void EndAtAnswer(Run run, Chat chat)
        {
            run.gotResult = true;
            var took = EditorApplication.timeSinceStartup - run.startedAt;
            if (took > 0) Add(chat, Kind.Done, took < 60 ? $"{took:0} s" : $"{(int)took / 60} min {(int)took % 60} s");
            FinishTurn(run, null, read: false);
        }

        /// FlexLab's Stop hook let the agent of `session` end its turn (main thread): the request ends now if its answer has come,
        /// else at the answer. A hook that sends it on doesn't come here; with no hook at all the result line ends it as before.
        internal static void StopPassed(string session)
        {
            if (string.IsNullOrEmpty(session)) return;
            var chat = All.Values.FirstOrDefault(x => x.session == session && Runs.ContainsKey(x.id));
            var run = RunOf(chat);
            if (run == null || !run.working) return;
            run.stopPassed = true;
            if (run.endSeen && run.helpers == 0 && run.stopping == 0) EndAtAnswer(run, chat);
            SaveRuns(); Changed?.Invoke();
        }

        /// The result's text is the last thing the agent wrote, already shown in place as it came.
        static bool SaidAlready(Chat chat, string text)
        {
            if (chat == null || string.IsNullOrWhiteSpace(text)) return false;
            int me = chat.lines.FindLastIndex(x => x.kind == Kind.Me && !x.queued && !x.midRun), ai = chat.lines.FindLastIndex(x => x.kind == Kind.Ai);
            return ai > me && chat.lines[ai].text == text.Trim();
        }

        /// After a request: the files it changed (since its checkpoint), each with its own revert.
        static void AddFiles(Chat chat)
        {
            var me = chat.lines.FindLastIndex(x => x.kind == Kind.Me && !x.queued && !x.midRun);
            if (me < 0 || chat.lines[me].checkpoint == null || chat.lines.Skip(me).Any(x => x.kind == Kind.Files)) return;
            List<(string status, string path)> diff;
            try { diff = Autosave.Diff(chat.lines[me].checkpoint).Where(d => !d.path.Contains("/Library/") && !d.path.StartsWith("Library/")).ToList(); } catch { return; }
            if (diff.Count == 0) return;
            Add(chat, Kind.Files, string.Join("\n", diff.Take(40).Select(d => d.status.Substring(0, 1) + "\t" + d.path)));
            chat.lines[chat.lines.Count - 1].checkpoint = chat.lines[me].checkpoint;
        }

        const int ClipMax = 4000;
        /// Stored step details are cut to about 4 KB each, so chat files stay small.
        static string Clip(string t) => t == null ? null : t.Length <= ClipMax ? t : t.Substring(0, ClipMax) + "\n… (" + (t.Length - ClipMax) + " more characters)";

        /// What a step was given, shown when its row is opened: the command, the edit (old → new), the check's code, the file and lines.
        static string StepDetail(string tool, JObject input)
        {
            if (input == null) return null;
            string S(string key) => (string)input[key];
            switch (tool)
            {
                case "Bash": return "$ " + S("command");
                case "Read":
                    var off = (int?)input["offset"]; var lim = (int?)input["limit"];
                    return S("file_path") + (off != null || lim != null ? $"\nlines {off ?? 1}–{(off ?? 1) + (lim ?? 2000) - 1}" : "");
                case "Edit": return S("file_path") + "\n" + Diff(S("old_string"), S("new_string"));
                case "MultiEdit":
                    return S("file_path") + "\n" + string.Join("\n…\n", (input["edits"] as JArray ?? new JArray()).Select(e => Diff((string)e["old_string"], (string)e["new_string"])));
                case "Write": return S("file_path") + "\n" + S("content");
                case "NotebookEdit": return S("notebook_path") + "\n" + S("new_source");
                case "Grep": return "“" + S("pattern") + "”" + (S("path") != null ? " in " + S("path") : "") + (S("glob") != null ? " (" + S("glob") + ")" : "");
                case "Glob": return S("pattern") + (S("path") != null ? " in " + S("path") : "");
                case "mcp__flexlab__run": return S("code") ?? S("file");
                case "Task": case "Agent": return S("description") + "\n\n" + S("prompt");
                case "WebFetch": return S("url");
                case "WebSearch": return S("query");
                default: return input.Count == 0 ? null : input.ToString(Newtonsoft.Json.Formatting.Indented);
            }
        }
        static string Diff(string old, string now) =>
            string.Join("\n", (old ?? "").Split('\n').Select(l => "- " + l)) + "\n" + string.Join("\n", (now ?? "").Split('\n').Select(l => "+ " + l));

        /// The plan, like in Claude Code: one checklist per request, updated in place (a `tasks` call, or a passing `run {done}`).
        static void ApplyPlan(Run run, Chat chat, JArray todos)
        {
            string Txt(JToken t) => ((string)t["text"] ?? ((string)t["status"] == "in_progress" ? (string)t["activeForm"] ?? (string)t["content"] : (string)t["content"]) ?? "").Replace("\n", " ").Trim();
            var planText = string.Join("\n", todos.Select(t => (string)t["status"] + "|" + Txt(t)));
            var lastMe = chat.lines.FindLastIndex(x => x.kind == Kind.Me && !x.queued && !x.midRun);
            var plan = chat.lines.FindLastIndex(x => x.kind == Kind.Plan);
            var before = plan > lastMe ? chat.lines[plan].text.Split('\n').Where(x => x.StartsWith("completed|")).Select(x => x.Substring(10)).ToHashSet() : new HashSet<string>();
            var mark = planMark.TryGetValue(chat.id, out var pm) && plan > lastMe ? pm : Math.Max(0, lastMe);
            var proof = ProofSince(chat, mark);
            Line planLine;
            if (plan > lastMe) { planLine = chat.lines[plan]; planLine.text = planText; Save(chat); Changed?.Invoke(); } else planLine = Add(chat, Kind.Plan, planText);
            // how long each task took: from when it went in progress (else from the last finished one, else from the request)
            long nowT = DateTime.Now.Ticks;
            long since = Math.Max(lastMe >= 0 ? chat.lines[lastMe].ticks : 0, lastDone.TryGetValue(chat.id, out var ld) ? ld : 0);
            foreach (var t in todos)
                if ((string)t["status"] == "in_progress") { taskStart.TryAdd(chat.id + "\u0001" + Txt(t), nowT); taskLine.TryAdd(chat.id + "\u0001" + Txt(t), mark); }
            foreach (var t in todos)
                if ((string)t["status"] == "completed" && !before.Contains(Txt(t)))
                {
                    long st = taskStart.TryGetValue(chat.id + "\u0001" + Txt(t), out var ts0) ? ts0 : since;
                    if (st == since) since = nowT;   // several marked done at once: the time goes to the first, not to each again
                    taskStart.Remove(chat.id + "\u0001" + Txt(t));
                    if (planLine != null && st > 0 && nowT - st >= 1e7)
                    {
                        planLine.took.RemoveAll(x => x.StartsWith(Txt(t) + "\u0001"));
                        planLine.took.Add(Txt(t) + "\u0001" + Math.Max(0, (int)Math.Round((nowT - st) / 1e7)));
                        lastDone[chat.id] = nowT;
                    }
                }
            bool proofGiven = false;
            foreach (var t in todos)
                if ((string)t["status"] == "completed" && !before.Contains(Txt(t)))
                {   // each task finished, with what proved it (or plainly: not checked). Its own checks: those since it went
                    // in progress; several marked done at once without their own start share one proof — it goes to the first only
                    var key = chat.id + "\u0001" + Txt(t);
                    var own = taskLine.TryGetValue(key, out var tl) ? ProofSince(chat, tl, Txt(t)) : proofGiven ? null : proof;
                    if (!taskLine.ContainsKey(key)) proofGiven = true;
                    taskLine.Remove(key);
                    planLine?.proof.RemoveAll(x => x.StartsWith(Txt(t) + "\u0001"));
                    planLine?.proof.Add(Txt(t) + "\u0001" + (own ?? "not checked"));
                    if (plan > lastMe) Add(chat, Kind.Done, "Finished: " + Txt(t) + "  · " + (own ?? "not checked"));
                }
            planMark[chat.id] = chat.lines.Count;
            SaveMarks();
            var cur = todos.FirstOrDefault(t => (string)t["status"] == "in_progress");
            if (run != null) run.now = cur != null ? Txt(cur) : "makes a plan";
            planSteps[chat.id] = 0;
        }

        /// run {done:"task"} whose rows all passed: that task is marked completed and the next pending one goes in progress.
        /// Null when the request has no plan; else what was marked (or that no task matches).
        internal static string MarkDone(string chatId, string done)
        {
            if (string.IsNullOrWhiteSpace(done) || chatId == null || !All.TryGetValue(chatId, out var chat)) return null;
            var lastMe = chat.lines.FindLastIndex(x => x.kind == Kind.Me && !x.queued && !x.midRun);
            var plan = chat.lines.FindLastIndex(x => x.kind == Kind.Plan);
            if (plan <= lastMe) return null;
            var todos = new JArray(chat.lines[plan].text.Split('\n').Where(l => l.Contains('|')).Select(l => new JObject { ["status"] = l.Substring(0, l.IndexOf('|')), ["text"] = l.Substring(l.IndexOf('|') + 1) }));
            var d = done.Trim();
            var hit = todos.FirstOrDefault(t => string.Equals((string)t["text"], d, StringComparison.OrdinalIgnoreCase))
                   ?? todos.FirstOrDefault(t => ((string)t["text"]).IndexOf(d, StringComparison.OrdinalIgnoreCase) >= 0 || d.IndexOf((string)t["text"], StringComparison.OrdinalIgnoreCase) >= 0);
            if (hit == null) return $"done: no task is “{d}” — the tasks are: " + string.Join(" · ", todos.Select(t => (string)t["text"]));
            if ((string)hit["status"] == "completed") return null;
            hit["status"] = "completed";
            if (!todos.Any(t => (string)t["status"] == "in_progress") && todos.FirstOrDefault(t => (string)t["status"] == "pending") is JToken next) next["status"] = "in_progress";
            ApplyPlan(RunOf(chat), chat, todos);
            var now = todos.FirstOrDefault(t => (string)t["status"] == "in_progress");
            return $"task “{hit["text"]}” marked completed" + (now != null ? $"; now in progress: “{now["text"]}”" : "; all tasks completed");
        }

        /// A step's result (from the "user" event's tool_result, by tool_use_id): its text, whether it failed, a check's pictures.
        static void StepResult(Chat chat, string id, JToken content, bool isError)
        {
            if (string.IsNullOrEmpty(id)) return;
            var step = chat.lines.FindLast(x => x.toolId == id); if (step == null) return;
            var text = content is JArray parts ? string.Join("\n", parts.Where(x => (string)x["type"] == "text").Select(x => (string)x["text"])) : (string)content ?? "";
            var head = text.TrimStart().Split('\n')[0];
            bool check = step.tool == "mcp__flexlab__run";
            // failed: Claude Code says so, or the reply is an error — for checks and other MCP tools also a refused connection or an exception
            // (not for reads and commands: a C# file is full of the word "Exception")
            step.failed = isError || head.StartsWith("ERROR") || head.StartsWith("Error:")
                || (check || (step.tool ?? "").StartsWith("mcp__")) && (text.Contains("ECONNREFUSED") || text.Contains("Exception"))
                || check && head.Contains(" ERROR ");
            step.result = Clip(text.Trim());
            if (step.tool == "Bash")   // "flexlab shot" and the like: the screenshot it wrote shows in the chat
                foreach (Match m in Regex.Matches(text, @"[^\s""'`]+\.(png|jpe?g)\b", RegexOptions.IgnoreCase)) AddShot(step, m.Value);
            if (check)
            {   // a check's screenshots come as paths ("shot: …", "sheet: … — open this one"): the sheet if there is one, else each shot
                var shots = Regex.Matches(text, @"^\s*(shot|sheet): (.+?\.(?:png|jpe?g))\b", RegexOptions.Multiline | RegexOptions.IgnoreCase).Cast<Match>().ToList();
                var sheet = shots.LastOrDefault(m => m.Groups[1].Value.ToLowerInvariant() == "sheet");
                foreach (var m in sheet != null ? new List<Match> { sheet } : shots.Take(6)) AddShot(step, m.Groups[2].Value.Trim(), copy: true);
            }
            if (content is JArray arr)
                foreach (var img in arr.Where(x => (string)x["type"] == "image"))
                    try
                    {
                        var dir = Path.Combine(Dir, "checks"); Directory.CreateDirectory(dir);
                        var f = Path.GetFullPath(Path.Combine(dir, $"{DateTime.Now:HHmmss}-{Guid.NewGuid().ToString("N").Substring(0, 4)}.jpg"));
                        File.WriteAllBytes(f, Convert.FromBase64String((string)img["data"])); step.files.Add(f);
                    }
                    catch { }
            Save(chat); Changed?.Invoke();
        }

        /// A picture the agent made or looked at, kept on its step so the chat shows it (not the person's own attachments: those show on their message).
        static void AddShot(Line step, string path, bool copy = false)
        {
            try
            {
                step.files ??= new List<string>();
                if (string.IsNullOrEmpty(path) || !FlexSystem.IsImage(path) || !File.Exists(path)) return;
                // copy: a check's shots are written over by the next one with the same name (sheet.png): the chat keeps its own copy
                var f = Keep(Path.GetFullPath(path), copy);
                if (f.StartsWith(Path.GetFullPath(AttachDir)) || step.files.Contains(f)) return;
                step.files.Add(f);
            }
            catch { }   // odd characters in agent text: no picture, no error
        }

        /// A picture or file the chat shows stays there: one outside the project (the agent's /tmp screenshots, a macOS screenshot
        /// dragged in from its temporary folder) is copied into Library/FlexLabLive/agent/media first and the chat keeps the copy —
        /// temporary folders get emptied, and the agent reuses its file names.
        public static string Keep(string full, bool always = false)
        {
            try
            {
                var proj = Path.GetFullPath(".") + Path.DirectorySeparatorChar;
                if (!File.Exists(full) || full.StartsWith(proj) && !always || new FileInfo(full).Length > 50_000_000) return full;
                var dir = Path.GetFullPath(Path.Combine(Dir, "media", DateTime.Now.ToString("yyyyMMdd")));
                Directory.CreateDirectory(dir);
                var copy = Path.Combine(dir, DateTime.Now.ToString("HHmmss-fff") + "-" + Path.GetFileName(full));
                File.Copy(full, copy, true);
                return copy;
            }
            catch { return full; }
        }

        /// An agent step in plain words.
        public static string Describe(string tool, JObject input)
        {
            string F(string key) => FlexSystem.FileName((string)input?[key] ?? "");   // agent text: no Path call (Windows throws on odd characters)
            string S(string key, int max = 40) => Short(((string)input?[key] ?? "").Replace('\n', ' ').Trim(), max);
            switch (tool)
            {
                case "Read": return Regex.IsMatch(F("file_path"), @"\.(png|jpe?g|gif|webp|bmp)$", RegexOptions.IgnoreCase) ? "looks at " + F("file_path") : "reads " + F("file_path");
                case "Write": return "writes " + F("file_path");   // decided when drawn, after the write: the file always exists by then
                case "Edit": case "MultiEdit": return "edits " + F("file_path");
                case "NotebookEdit": return "edits " + F("notebook_path");
                case "Glob": return "finds files " + S("pattern");
                case "Grep": return "searches the code for “" + S("pattern") + "”";
                case "LS": return "looks in the folder " + F("path");
                case "TodoWrite": case "TaskCreate": case "TaskUpdate": return "updates the plan";
                case "Task": case "Agent": return "gives a part to a helper agent: " + S("description");
                case "mcp__flexlab__run": return LiveAgentWindow.RunTitle(input);
                case "mcp__flexlab__status": return "checks how the last code change went";
                case "WebFetch": return "reads a web page " + (Uri.TryCreate((string)input?["url"] ?? "", UriKind.Absolute, out var u) ? u.Host : "");
                case "WebSearch": return "searches the web: " + S("query");
                case "Skill": return "uses the skill " + S("skill");
                case "ToolSearch": return "loads more tools";
                case "AskUserQuestion": return "asks you a question";
                case "BashOutput": case "TaskOutput": return "reads the output of a command";
                case "KillShell": case "KillBash": case "TaskStop": return "stops a command";
                case "Bash": return DescribeShell((string)input?["command"] ?? "");
                default:
                    var mcp = Regex.Match(tool ?? "", @"^mcp__(.+?)__(.+)$");
                    return mcp.Success ? $"uses {mcp.Groups[1].Value}: {mcp.Groups[2].Value.Replace('_', ' ')}" : tool;
            }
        }

        /// A shell command in plain words: what it changes first (if anything), then the FlexLab command in it; otherwise its first
        /// real command (after `cd … &&`).
        static string DescribeShell(string cmd)
        {
            var flex = cmd.Contains("flexlab run") ? (cmd.Contains("--everywhere") ? "checks in the game for everyone in the room" : "checks in the game")
                : cmd.Contains("flexlab wait") ? "waits for the code change to apply"
                : cmd.Contains("flexlab restart") ? "restarts Play"
                : cmd.Contains("flexlab shot") ? "takes a screenshot of the game"
                : cmd.Contains("flexlab status") ? "checks how the last code change went"
                : cmd.Contains("flexlab undo") ? "undoes the last code change"
                : cmd.Contains("flexlab commit") ? "saves to git"
                : cmd.Contains("hot-status") || cmd.Contains("run-result") ? "reads the check result" : null;
            // files written with a heredoc (the check's own agent-run.txt is part of the check)
            var written = Regex.Matches(cmd, @"(?:^|[\s;&])(?:cat|tee)\b[^\n]*?>\s*['""]?([^\s'""<>|&;]+)").Cast<Match>()
                .Select(m => FlexSystem.FileName(m.Groups[1].Value)).Where(f => f != "agent-run.txt").Distinct().ToList();
            var part = Regex.Split(cmd.Trim(), @"\s*(?:&&|\|\||;|\n)\s*").Select(p => p.Trim()).FirstOrDefault(p => p.Length > 0 && !Regex.IsMatch(p, @"^cd(\s|$)")) ?? "";
            var first = written.Count > 0 && cmd.Contains("<<") ? "writes " + string.Join(", ", written.Take(3)) + (written.Count > 3 ? "…" : "")
                : flex != null && cmd.Contains("agent-run.txt") ? null : DescribePart(part, cmd);
            if (flex == null) return first ?? "writes the check";
            bool changes = first != null && Regex.IsMatch(first, @"^(writes|edits|runs a Python|marks|deletes|moves|copies)");
            return changes ? first + ", then " + flex : flex;
        }

        static string DescribePart(string part, string cmd)
        {
            string File1(string s) { var m = Regex.Match(s, @"(?:^|\s)([^\s'""<>|&;]+\.[A-Za-z0-9]{1,8})(?=['""]?(\s|$))"); return m.Success ? FlexSystem.FileName(m.Groups[1].Value) : "files"; }
            var w = part.Split(' ')[0];
            switch (w)
            {
                case "unity": var c = Regex.Match(part, @"^unity\s+command\s+([\w.-]+(?:\s+[\w.-]+)?)"); return c.Success ? "runs the Unity command " + c.Groups[1].Value : "runs the Unity CLI";
                case "cat": case "head": case "tail": case "less": case "wc": return "reads " + File1(part);
                case "sed": return Regex.IsMatch(part, @"\s-i\b") ? "edits " + File1(part) : "reads part of " + File1(part);
                case "grep": case "rg": case "ag": return "searches the code";
                case "ls": case "find": case "tree": return "looks through folders";
                case "mkdir": return "makes a folder";
                case "rm": return "deletes " + File1(part);
                case "mv": return "moves " + File1(part);
                case "cp": return "copies " + File1(part);
                case "touch": return "marks " + File1(part) + " changed";
                case "echo": case "printf": return part.Contains(">") ? "edits " + File1(part.Substring(part.LastIndexOf('>'))) : "prints a line";
                case "sleep": return "waits";
                case "git": var g = part.Split(' '); return "git " + (g.Length > 1 ? g[1] : "");
                case "python": case "python3":
                    // a script that rewrites a file: name it
                    var py = Regex.Match(cmd, @"['""]([^'""\s]+\.(?:cs|shader|hlsl|json|md|txt|uss|uxml|asmdef))['""]");
                    return py.Success && cmd.Contains("open(") ? "edits " + FlexSystem.FileName(py.Groups[1].Value) : "runs a Python script";
                case "node": case "npx": case "npm": return "runs " + w;
                case "sips": case "magick": case "convert": case "ffmpeg": return "processes an image or video";
                case "open": return "opens " + File1(part);
                default: return part.Contains("Blender") ? "runs Blender" : "runs: " + Short(part, 50);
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
    /// Unity takes the window away in some layouts: a maximized view (Play Maximized, a maximized Scene view) hides the docked
    /// windows, and if scripts reload while the layout is rebuilt (a Play restart, FlexLab applying Play edits) Unity can't find this
    /// window's type and drops it ("Invalid editor window … Failed to load"). FlexLab AI remembers that the window is wanted while it
    /// is open and opens it again, docked as before, as soon as nothing is maximized and Unity isn't switching Play or compiling.
    /// Only the person closing it (no maximize, no Play switch around) forgets it. It also opens with the project.
    [InitializeOnLoad]
    static class AgentWindowKeeper
    {
        // per project and kept over an editor restart: FlexLab AI opens with the project (beside the Inspector) until the person closes it
        static readonly string Key = "FlexLab.Live.AgentWindowWanted." + Application.dataPath.GetHashCode();
        static double next, changedAt = -100;
        static bool seenOpen;   // open at the previous look, in a plain layout
        static AgentWindowKeeper()
        {
            // batchmode (tests, CI, another agent's background Unity): no one's screen to open it on — it would float over their apps
            if (Application.isBatchMode) return;
            EditorApplication.playModeStateChanged += _ => changedAt = EditorApplication.timeSinceStartup;
            changedAt = EditorApplication.timeSinceStartup;   // after a script reload: as after a switch
            EditorApplication.update += Look;
        }
        static void Look()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now < next) return;
            next = now + 0.5;
            bool open = EditorWindow.HasOpenInstances<LiveAgentWindow>();
            bool maximized = Resources.FindObjectsOfTypeAll<EditorWindow>().Any(w => w && w.maximized);
            bool switching = EditorApplication.isPlayingOrWillChangePlaymode != EditorApplication.isPlaying || EditorApplication.isCompiling || now - changedAt < 2;
            if (open) { EditorPrefs.SetBool(Key, true); seenOpen = !maximized && !switching; return; }
            bool closedByPerson = seenOpen && !maximized && !switching;
            seenOpen = false;
            if (closedByPerson) { EditorPrefs.SetBool(Key, false); return; }
            if (!EditorPrefs.GetBool(Key, true) || maximized || switching) return;
            var inspector = typeof(Editor).Assembly.GetType("UnityEditor.InspectorWindow");
            var w = inspector != null ? EditorWindow.GetWindow<LiveAgentWindow>("FlexLab AI", false, inspector) : EditorWindow.GetWindow<LiveAgentWindow>("FlexLab AI", false);
            w.minSize = new Vector2(280, 300);
        }
    }

    /// A menu drawn inside FlexLab AI's window: rounded, dark, in the chat's font (not an OS menu or a separate square window).
    /// Its calls are GenericMenu's, so a menu reads the same; from another window it falls back to a GenericMenu.
    sealed class FlexMenu
    {
        internal sealed class Item { public string title, sub, hint, badge; public bool on, enabled = true, header; public Action act; }
        internal readonly List<Item> items = new();   // null: a separator
        internal Action<Rect> card; internal Vector2 cardSize; internal bool numbered;
        public void AddItem(GUIContent c, bool on, Action act) => items.Add(new Item { title = c.text, on = on, act = act });
        public void AddItem(string title, bool on, Action act, string hint = null, string sub = null, string badge = null, bool enabled = true) =>
            items.Add(new Item { title = title, on = on, act = act, hint = hint, sub = sub, badge = badge, enabled = enabled });
        public void AddDisabledItem(GUIContent c) => items.Add(new Item { title = c.text, enabled = false, header = items.Count == 0 });
        public void AddHeader(string title) => items.Add(new Item { title = title, enabled = false, header = true });
        public void AddSeparator(string _ = "") => items.Add(null);
        public void DropDown(Rect r) => LiveAgentWindow.OpenMenu(this, r, false);
        /// From the chip, its bottom level with the bottom of `box` (the limits card ends where the message box ends)
        public void DropDown(Rect r, Rect box) => LiveAgentWindow.OpenMenu(this, r, false, box.yMax);
        public void ShowAsContext() => LiveAgentWindow.OpenMenu(this, new Rect(Event.current.mousePosition, Vector2.zero), true);
        public static FlexMenu Card(Vector2 size, Action<Rect> draw) => new FlexMenu { card = draw, cardSize = size };

        internal const float Pad = 6, Row = 28, SubRow = 46, Head = 24, Sep = 9;
        internal static float H(Item it) => it == null ? Sep : it.header ? Head : it.sub != null ? SubRow : Row;
        internal bool Checks => items.Any(i => i != null && i.on);
        internal Vector2 Size()
        {
            if (card != null) return cardSize;
            var ts = S(13, text, false); var ss = S(11, muted, false);
            float w = 170;
            foreach (var it in items.Where(i => i != null))
                w = Mathf.Max(w, (Checks ? 30 : 14) + Mathf.Max(ts.CalcSize(new GUIContent(it.title)).x + (it.badge != null ? ss.CalcSize(new GUIContent(it.badge)).x + 26 : 0),
                    it.sub != null ? ss.CalcSize(new GUIContent(it.sub)).x : 0) + (numbered ? 34 : 18) + Pad * 2);
            return new Vector2(Mathf.Min(w, 400), Pad * 2 + items.Sum(H));
        }
        /// Outside FlexLab AI's window: the same items as a GenericMenu.
        internal GenericMenu Generic()
        {
            var m = new GenericMenu();
            foreach (var it in items)
                if (it == null) m.AddSeparator("");
                else if (!it.enabled || it.act == null) m.AddDisabledItem(new GUIContent(it.title.Replace("/", "∕")));
                else { var a = it.act; m.AddItem(new GUIContent(it.title.Replace("/", "∕")), it.on, () => a()); }
            return m;
        }
    }

    /// The limits card (a click on "5-hour 4% · Week 28%"), like Claude Desktop's: each limit, when it resets, how much is used.
    static class UsageCard
    {
        /// "Dec 12 at 5pm (Asia/Baku)" → "Dec 12 at 5pm": the time zone is the user's own
        internal static string When(string resets) => Regex.Replace(resets, @"\s*\([^)]*/[^)]*\)$", "");
        internal static Vector2 Size => new Vector2(320, 16 + 40 * Math.Max(1, LiveAgent.Limits.Count));
        internal static void Draw(Rect r)
        {
            var name = S(12, text, false, FontStyle.Normal, TextAnchor.MiddleLeft); var right = S(11, muted, false, FontStyle.Normal, TextAnchor.MiddleRight);
            float y = 10;
            if (LiveAgent.Limits.Count == 0) GUI.Label(new Rect(16, y, r.width - 32, 20), "Checking the limits…", S(12, muted, false, FontStyle.Normal, TextAnchor.MiddleLeft));
            foreach (var l in LiveAgent.Limits)
            {
                float w = r.width - 32;
                GUI.Label(new Rect(16, y, 130, 18), l.name, name);
                GUI.Label(new Rect(140, y, w + 16 - 140, 18), (l.resets != null ? "Resets " + When(l.resets) + "   " : "") + l.used + "%", right);
                Box(new Rect(16, y + 22, w, 4), line, 2);
                Box(new Rect(16, y + 22, w * Mathf.Clamp01(l.used / 100f), 4), accent, 2);
                y += 40;
            }
        }
    }

    public class LiveAgentWindow : EditorWindow, IHasCustomMenu
    {
        // ── typing goes on across a Play switch or a script reload: entering Play puts the Game view in front and a reload
        // drops the cursor, so whoever was typing here lost the input mid-word. Who was typing is noted just before and the
        // window and cursor are given back just after. ──
        const string TypingKey = "FlexLabLive.typing";
        static bool Typing => EditorWindow.focusedWindow is LiveAgentWindow w && w.inputFocusedNow;
        [InitializeOnLoadMethod] static void KeepTyping()
        {
            AssemblyReloadEvents.beforeAssemblyReload += () => { if (Typing) SessionState.SetBool(TypingKey, true); };
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingEditMode || s == PlayModeStateChange.ExitingPlayMode) { if (Typing) SessionState.SetBool(TypingKey, true); }
                else GiveTypingBack();
            };
            GiveTypingBack();
        }
        /// Run something that opens or focuses a window (the restart countdown) without taking the chat's cursor away.
        internal static void KeepFocusThrough(Action a)
        {
            var w = EditorWindow.focusedWindow as LiveAgentWindow; bool typing = w != null && w.inputFocusedNow;
            a();
            if (w == null) return;
            EditorApplication.delayCall += () => { if (!w) return; w.Focus(); if (typing) w.focusInput = true; w.Repaint(); };
        }
        static void GiveTypingBack()
        {
            if (!SessionState.GetBool(TypingKey, false)) return;
            EditorApplication.delayCall += () => EditorApplication.delayCall += () =>   // after Unity has put its own window in front
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode != EditorApplication.isPlaying) return;   // still switching: the next state change does it
                SessionState.EraseBool(TypingKey);
                var w = Resources.FindObjectsOfTypeAll<LiveAgentWindow>().FirstOrDefault(); if (w == null) return;
                w.Focus(); w.focusInput = true; w.Repaint();
            };
        }
        // ── Cmd/Ctrl+Z in the chat: like any chat app it undoes typing, not the scene. Unity's Edit ▸ Undo is a global shortcut;
        // one bound to this window wins while the window is in front. Outside the input it is Unity's Undo as usual. ──
        [SerializeField] List<string> undoText = new(), redoText = new();
        internal bool InInput => inputFocusedNow; internal bool HasDraft => !string.IsNullOrWhiteSpace(input);
        string prevInput = ""; double lastTypeAt; bool inputFocusedNow; int caretAt = -1; string caretFor; bool ownFull;
        void NoteTyping()
        {
            if (input == prevInput) return;
            var now = EditorApplication.timeSinceStartup;
            // one step per burst of typing (a pause starts a new one), and always one before a big change (a send, a paste, dictation)
            if (now - lastTypeAt > 0.8 || Math.Abs(input.Length - prevInput.Length) > 3) { undoText.Add(prevInput); if (undoText.Count > 200) undoText.RemoveAt(0); }
            redoText.Clear(); lastTypeAt = now; prevInput = input; TypingHold.Note();
        }
        void TypingStep(bool undo)
        {
            var from = undo ? undoText : redoText; var to = undo ? redoText : undoText;
            if (from.Count == 0) return;
            to.Add(input); input = prevInput = from[from.Count - 1]; from.RemoveAt(from.Count - 1);
            releaseInput = true; caretToEnd = true; Repaint();
        }
        [UnityEditor.ShortcutManagement.Shortcut("FlexLab AI/Undo typing", typeof(LiveAgentWindow), KeyCode.Z, UnityEditor.ShortcutManagement.ShortcutModifiers.Action)]
        static void UndoKey(UnityEditor.ShortcutManagement.ShortcutArguments a)
        { if (a.context is LiveAgentWindow w && w.inputFocusedNow) w.TypingStep(true); else Undo.PerformUndo(); }
        [UnityEditor.ShortcutManagement.Shortcut("FlexLab AI/Redo typing", typeof(LiveAgentWindow), KeyCode.Z, UnityEditor.ShortcutManagement.ShortcutModifiers.Action | UnityEditor.ShortcutManagement.ShortcutModifiers.Shift)]
        static void RedoKey(UnityEditor.ShortcutManagement.ShortcutArguments a)
        { if (a.context is LiveAgentWindow w && w.inputFocusedNow) w.TypingStep(false); else Undo.PerformRedo(); }
        [UnityEditor.ShortcutManagement.Shortcut("FlexLab AI/Redo typing (Ctrl+Y)", typeof(LiveAgentWindow), KeyCode.Y, UnityEditor.ShortcutManagement.ShortcutModifiers.Action)]
        static void RedoKeyY(UnityEditor.ShortcutManagement.ShortcutArguments a) => RedoKey(a);

        [SerializeField] string input = ""; Vector2 scroll, sideScroll; bool focusInput, stick = true; string sig = ""; double lastPaint;
        string renaming, renameText = ""; readonly HashSet<string> expanded = new();
        [SerializeField] List<string> attach = new(); bool dragging;   // the draft and its attachments stay over a script reload
        static readonly Dictionary<string, Texture2D> thumbs = new();
        // Several FlexLab AI windows can be open (docked top and bottom, say), each with its own chat, input, attachments,
        // scroll and list. Saved with the window (the layout, a script reload): the chat it shows and whether its list is open.
        [SerializeField] string chatId;
        [SerializeField] bool chatsOpen, chatsOpenSet;
        [SerializeField] string seenBranch;   // the git branch this window last showed chats of
        [SerializeField] bool extra;   // opened by "New window" (FlexLab AI's own Open() leaves it where it is)
        /// The window the person used last: a chat opened by code (a fork, say) shows there.
        static LiveAgentWindow lastUsed;
        /// The chat this window shows (a deleted or archived one: the chat in use instead).
        LiveAgent.Chat Chat
        {
            get
            {
                var c = LiveAgent.Get(chatId);
                if (c == null || c.archived) { c = LiveAgent.Current; if (c.archived) c = LiveAgent.ChatsFor(null).FirstOrDefault() ?? LiveAgent.NewChat(null); }
                var b = LiveAgent.GitBranch;
                if (b != seenBranch)
                {   // another git branch: its own latest chat (or a new one) — unless the agent is still working in this one
                    if (!LiveAgent.OnBranch(c) && !LiveAgent.BusyIn(c)) c = LiveAgent.ChatsFor(null).FirstOrDefault() ?? LiveAgent.NewChat(null);
                    seenBranch = b; showOther = false;
                }
                chatId = c.id;
                return c;
            }
        }
        /// Show a chat here (the one shown before goes if it is empty and no other window shows it).
        void ShowChat(LiveAgent.Chat c)
        {
            var was = LiveAgent.Get(chatId);
            chatId = c.id; lastUsed = this;
            LiveAgent.Open(c, was);
            Repaint();
        }
        /// Some open FlexLab AI window shows this chat.
        public static bool Shows(string id) => ChatPage.Shows(id) || Resources.FindObjectsOfTypeAll<LiveAgentWindow>().Any(w => w && w.chatId == id);
        void Opened(LiveAgent.Chat c) { if (lastUsed == this || lastUsed == null && Resources.FindObjectsOfTypeAll<LiveAgentWindow>().Length == 1) { chatId = c.id; Repaint(); } }
        static readonly Dictionary<string, int> seenCount = new(), newFrom = new();   // per chat: lines seen with the window in focus; where "New" goes
        static void Wave(float x0, float x1, float y)
        {
            if (x1 - x0 < 8) return;
            var pts = new List<Vector3>(); for (float x = x0; x <= x1; x += 1.5f) pts.Add(new Vector3(x, y + 1.6f * Mathf.Sin((x - x0) * Mathf.PI * 2 / 11f)));
            Handles.DrawAAPolyLine(1.6f, pts.ToArray());
        }
        void OnFocus() { if (Chat is LiveAgent.Chat fc && seenCount.TryGetValue(fc.id, out var sn) && fc.lines.Count > sn) newFrom[fc.id] = sn; lastUsed = this; LiveAgent.SetCurrent(Chat); if (LiveAgent.TakeBack(Chat) == null) Repaint(); }

        public void AddItemsToMenu(GenericMenu menu)
        {
            menu.AddItem(new GUIContent("New window"), false, NewWindow);
            if (ChatPage.Enabled) menu.AddItem(new GUIContent("Open outside Unity (keeps working while scripts reload)"), false, ChatPage.Open);
            menu.AddItem(new GUIContent("FlexLab MCP"), false, () => AgentSendWindow.Open());
            // what Claude Code / Desktop / Cursor / Codex changed through FlexLab's tools in its last turn (AgentTurns)
            menu.AddItem(new GUIContent("Rewind outside agent's last turn…"), false, AgentTurns.RewindAsk);
            // conversations of this project started in the Claude app or a terminal: open one here as a chat
            var outside = LiveAgent.OutsideConversations();
            if (outside.Count == 0) menu.AddDisabledItem(new GUIContent("Open conversation from Claude app or terminal/None for this project"));
            foreach (var o in outside)
                menu.AddItem(new GUIContent("Open conversation from Claude app or terminal/" + When(o.at.Ticks) + " — " + o.title.Replace("/", "∕")), false, () => ShowChat(LiveAgent.OpenOutside(o)));
        }
        /// This chat's conversation goes on in the Claude desktop app; FlexLab's tools and rules there need FlexLab connected.
        void OpenInClaudeApp(LiveAgent.Chat c)
        {
            if (!FlexConnect.Connected)
            {
                int a = EditorUtility.DisplayDialogComplex("Open in Claude app",
                    "The Claude app has FlexLab's tools (Unity, checks in the game) and rules in this project only when FlexLab is connected to Claude Code.", "Connect and open", "Cancel", "Open without");
                if (a == 1) return;
                if (a == 0) FlexConnect.Connect();
            }
            if (LiveAgent.OpenInClaudeApp(c) is string why) ShowNotification(new GUIContent(why), 4);
        }
        /// This chat in a FlexLab AI window of its own, beside this one (a window already showing it comes to the front).
        void OpenInNewWindow(LiveAgent.Chat c)
        {
            var have = Resources.FindObjectsOfTypeAll<LiveAgentWindow>().FirstOrDefault(x => x && x != this && x.chatId == c.id);
            if (have != null) { have.Focus(); return; }
            var w = CreateWindow<LiveAgentWindow>("FlexLab AI", typeof(LiveAgentWindow));
            w.extra = true; w.chatId = c.id; w.chatsOpen = false; w.chatsOpenSet = true;
            w.titleContent = new GUIContent(" " + (c.Title.Length > 24 ? c.Title.Substring(0, 23) + "…" : c.Title), TubeTab); w.minSize = new Vector2(280, 300);
            w.focusInput = true; w.stick = true; lastUsed = w; w.Repaint();
        }
        /// One more FlexLab AI window with its own new chat, as a tab beside this one: drag its tab to the top or bottom to see both.
        void NewWindow()
        {
            var w = CreateWindow<LiveAgentWindow>("FlexLab AI", typeof(LiveAgentWindow));
            w.extra = true; w.chatId = LiveAgent.NewChat(null).id; w.chatsOpen = false; w.chatsOpenSet = true;
            w.titleContent = new GUIContent(" FlexLab AI", TubeTab); w.minSize = new Vector2(280, 300);
            w.focusInput = true; lastUsed = w; w.Repaint();
        }
        static bool SidebarOn { get => EditorPrefs.GetBool("FlexLab.Live.AgentSidebar", true); set => EditorPrefs.SetBool("FlexLab.Live.AgentSidebar", value); }
        const float Header = 40, SideW = 250, MaxW = 760, SideMin = 160, ChatMin = 320, SlideTime = 0.16f;
        // The chat list slides in and out (like the browser FlexLab's list): it keeps its width, and the chat moves aside.
        // sideShown: how far it is in (0..1), sliding from slideFrom to slideTo since slideAt.
        float sideShown = -1, slideFrom, slideTo; double slideAt;
        bool drawer;     // a narrow window: the list lies over the chat until a chat is picked (not remembered)
        float wrapW;     // while the list slides, the chat lays its text out for this width (no re-wrapping every frame)
        bool Sliding => sideShown >= 0 && sideShown != slideTo;
        float Slide(bool open)
        {
            float to = open ? 1 : 0, now = (float)EditorApplication.timeSinceStartup;
            if (sideShown < 0) { sideShown = slideFrom = slideTo = to; return to; }
            if (to != slideTo) { slideFrom = sideShown; slideTo = to; slideAt = now; }
            float k = Mathf.Clamp01((float)(now - slideAt) / SlideTime);
            k = 1 - (1 - k) * (1 - k) * (1 - k);   // ease out
            return sideShown = k >= 1 ? slideTo : Mathf.Lerp(slideFrom, slideTo, k);
        }
        // The divider between the list and the chat: drag to resize the list (the chat keeps at least ChatMin), double-click for the default.
        static float SideSaved { get => EditorPrefs.GetFloat("FlexLab.Live.AgentSideW", SideW); set => EditorPrefs.SetFloat("FlexLab.Live.AgentSideW", value); }
        float sideW = -1, dragDx;
        float SideWidth(float W) { if (sideW < 0) sideW = SideSaved; return Mathf.Clamp(sideW, SideMin, Mathf.Max(SideMin, W - ChatMin)); }
        void Divider(int id, Rect handle, float sw, float W, float H)
        {
            var e = Event.current; bool hot = GUIUtility.hotControl == id;
            EditorGUIUtility.AddCursorRect(hot ? new Rect(0, 0, W, H) : handle, MouseCursor.ResizeHorizontal);
            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseDown when e.button == 0 && handle.Contains(e.mousePosition):
                    if (e.clickCount == 2) { sideW = SideW; SideSaved = sideW; }
                    else { GUIUtility.hotControl = id; dragDx = e.mousePosition.x - sw; }
                    e.Use(); Repaint(); break;
                case EventType.MouseDrag when hot:
                    sideW = Mathf.Clamp(e.mousePosition.x - dragDx, SideMin, Mathf.Max(SideMin, W - ChatMin)); e.Use(); Repaint(); break;
                case EventType.MouseUp when hot:
                    GUIUtility.hotControl = 0; SideSaved = sideW = SideWidth(W); e.Use(); Repaint(); break;
                case EventType.Repaint when hot || Over(handle):
                    Box(new Rect(sw - 1.5f, 0, 3, H), new Color(accent.r, accent.g, accent.b, hot ? 0.9f : 0.5f), 0); break;
            }
        }
        // the list's own button and the chat header's open and close it in either mode (the mode of the last drawn frame)
        bool narrowNow;
        void ShowChats(bool on) { if (narrowNow) drawer = on; else chatsOpen = SidebarOn = on; Repaint(); }

        /// Something to send, handed from elsewhere (the Replay window): attached to this chat's input with a draft, ready to send.
        bool recBlink; double recPaint;   // the REC dot blinks: a repaint a few times a second while recording

        public static void Hand(List<string> files, string draft)
        {
            Open();
            var w = lastUsed != null ? lastUsed : Resources.FindObjectsOfTypeAll<LiveAgentWindow>().FirstOrDefault();
            if (w == null) return;
            foreach (var f in files) if (!w.attach.Contains(f)) w.attach.Add(f);
            if (string.IsNullOrWhiteSpace(w.input)) w.input = draft; else if (!w.input.Contains(draft)) w.input = w.input.TrimEnd() + "\n" + draft;
            w.focusInput = true; w.Focus(); w.Repaint();
        }

        public static void Open()
        {
            var inspector = typeof(Editor).Assembly.GetType("UnityEditor.InspectorWindow");
            // a lost floating window (e.g. after the package was reinstalled) — close it and open a new one docked next to the Inspector
            if (inspector != null && HasOpenInstances<LiveAgentWindow>())
                foreach (var old in Resources.FindObjectsOfTypeAll<LiveAgentWindow>())
                    if (!old.docked && !old.extra) { try { old.Close(); } catch { DestroyImmediate(old); } }   // a window with no place on screen can't Close()
            var w = inspector != null ? GetWindow<LiveAgentWindow>("FlexLab AI", true, inspector) : GetWindow<LiveAgentWindow>("FlexLab AI", true);
            w.titleContent = new GUIContent(" FlexLab AI", TubeTab); w.minSize = new Vector2(280, 300);
            w.focusInput = true;
        }

        void OnEnable()
        {
            FlexUpdate.CheckSoon(); FlexUpdate.Changed += Repaint; LiveAgent.Changed += Repaint; LiveAgent.Opened += Opened; ScenePins.Changed += Repaint; FlexDictation.Changed += OnDictation; Selection.selectionChanged += SelectionChanged; wantsMouseMove = true; titleContent = new GUIContent(" FlexLab AI", TubeTab);
            if (!chatsOpenSet) { chatsOpen = SidebarOn; chatsOpenSet = true; }   // a window from before: the list as it was
        }
        [InitializeOnLoadMethod] static void MarkNumbers() => ScenePins.Taken = () =>
            LiveAgent.Current?.lines.SelectMany(l => l.files ?? new List<string>()).Where(ScenePins.IsRef)
                .Select(f => int.TryParse(f.Substring(5).Split('|').ElementAtOrDefault(1), out var n) ? n : 0).DefaultIfEmpty(0).Max() ?? 0;
        void OnDisable() { FlexUpdate.Changed -= Repaint; LiveAgent.Changed -= Repaint; LiveAgent.Opened -= Opened; ScenePins.Changed -= Repaint; FlexDictation.Changed -= OnDictation; Selection.selectionChanged -= SelectionChanged; if (lastUsed == this) lastUsed = null; if (dictWindow == this) dictWindow = null; }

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
            if (recBlink && (!EditorApplication.isPlaying || EditorApplication.timeSinceStartup - recPaint > 0.3)) { recPaint = EditorApplication.timeSinceStartup; recBlink = EditorApplication.isPlaying; Repaint(); }
            if (LiveAgent.Busy && EditorApplication.timeSinceStartup - lastPaint > 0.05 || Sliding) Repaint();
            Blink(this);
        }

        void OnGUI()
        {
            Init();
            var e = Event.current;
            if (e.type == EventType.MouseDown || e.type == EventType.ScrollWheel) TypingHold.Touch();   // a click or scroll here: a script reload waits a moment, not freezing it mid-use
            drawingNow = this; guiOrigin = GUIUtility.GUIToScreenPoint(Vector2.zero);
            try {
            if (menu != null && menuIn == this && MenuEvent(e)) return;
            if ((e.type == EventType.MouseDown || e.type == EventType.KeyDown) && lastUsed != this) { lastUsed = this; LiveAgent.SetCurrent(Chat); }
            // files and folders dropped from Finder / Explorer / the Project window → attached
            DropRef(e);   // a tile from the strip dropped on the input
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
            if (menu != null && menuIn == this) DrawMenu();
            } finally { drawingNow = null; }
        }

        // ── menus drawn in the window (FlexMenu): rounded and dark like the cards, over everything, closed by a click outside or Esc ──
        static LiveAgentWindow drawingNow, menuIn; Vector2 guiOrigin;
        static FlexMenu menu; static Rect menuRect; static int menuHover = -1;
        internal static void OpenMenu(FlexMenu m, Rect anchor, bool atMouse, float bottom = -1)
        {
            var w = drawingNow;
            if (w == null) { if (m.card == null) m.Generic().DropDown(anchor); return; }   // another window: an OS menu
            var sr = GUIUtility.GUIToScreenRect(anchor);
            var a = new Rect(sr.x - w.guiOrigin.x, sr.y - w.guiOrigin.y, sr.width, sr.height);
            var size = m.Size(); float W = w.position.width, H = w.position.height;
            float x = Mathf.Clamp(atMouse ? a.x : a.xMax - size.x > 6 && a.x + size.x > W - 6 ? a.xMax - size.x : a.x, 6, Mathf.Max(6, W - size.x - 6));
            float y = atMouse ? a.y : bottom >= 0 ? a.y + (bottom - anchor.y) - size.y : a.y - size.y - 6;   // above the chip: the chips sit at the bottom
            if (y < 6) y = atMouse ? 6 : a.yMax + 6;
            y = Mathf.Clamp(y, 6, Mathf.Max(6, H - size.y - 6));
            menu = m; menuRect = new Rect(x, y, size.x, size.y); menuIn = w; menuHover = -1; w.Repaint();
        }
        static void CloseMenu() { var w = menuIn; menu = null; menuIn = null; menuHover = -1; HoverTip.Hide(); if (w) w.Repaint(); }
        void OnLostFocus() { if (menuIn == this) CloseMenu(); }

        int MenuHit(Vector2 p)
        {
            if (menu.card != null || !menuRect.Contains(p)) return -1;
            float y = menuRect.y + FlexMenu.Pad;
            for (int i = 0; i < menu.items.Count; i++) { float h = FlexMenu.H(menu.items[i]); if (p.y >= y && p.y < y + h) return menu.items[i] is { header: false } ? i : -1; y += h; }
            return -1;
        }
        Rect MenuRow(int i) { float y = menuRect.y + FlexMenu.Pad; for (int k = 0; k < i; k++) y += FlexMenu.H(menu.items[k]); return new Rect(menuRect.x + FlexMenu.Pad, y, menuRect.width - FlexMenu.Pad * 2, FlexMenu.H(menu.items[i])); }

        /// The open menu takes the mouse and Esc first; true when the event was its own.
        bool MenuEvent(Event e)
        {
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) { CloseMenu(); e.Use(); return true; }
            if (e.type == EventType.KeyDown && menu.numbered && e.keyCode >= KeyCode.Alpha1 && e.keyCode <= KeyCode.Alpha9)
            {
                var pick = menu.items.Where(i => i != null && !i.header && i.enabled).ElementAtOrDefault(e.keyCode - KeyCode.Alpha1);
                if (pick?.act != null) { CloseMenu(); EditorApplication.delayCall += () => pick.act(); }
                e.Use(); return true;
            }
            if (e.type == EventType.MouseMove || e.type == EventType.MouseDrag)
            {
                int h = MenuHit(e.mousePosition);
                if (h != menuHover)
                {
                    menuHover = h;
                    if (h >= 0 && menu.items[h].hint is string hint) HoverTip.Show(GUIUtility.GUIToScreenRect(MenuRow(h)), hint); else HoverTip.Hide();
                }
                Repaint(); return false;
            }
            if (e.type == EventType.MouseDown)
            {
                if (!menuRect.Contains(e.mousePosition)) { CloseMenu(); e.Use(); return true; }
                int i = MenuHit(e.mousePosition);
                if (i >= 0 && menu.items[i] is { enabled: true, act: not null } it) { CloseMenu(); EditorApplication.delayCall += () => it.act(); }
                e.Use(); return true;
            }
            if ((e.type == EventType.MouseUp || e.type == EventType.ScrollWheel) && menuRect.Contains(e.mousePosition)) { e.Use(); return true; }
            return false;
        }

        void DrawMenu()
        {
            var r = menuRect;
            Box(new Rect(r.x - 1, r.y + 2, r.width + 2, r.height + 2), new Color(0, 0, 0, 0.25f), 12);   // a soft shadow
            Box(r, bg, 10); Frame(r, line, 10);
            if (menu.card != null) { GUI.BeginGroup(r); menu.card(new Rect(0, 0, r.width, r.height)); GUI.EndGroup(); return; }
            bool checks = menu.Checks; int n = 0;
            var ts = S(13, text, false, FontStyle.Normal, TextAnchor.MiddleLeft); var off = S(13, faint, false, FontStyle.Normal, TextAnchor.MiddleLeft);
            var hs = S(11, muted, false, FontStyle.Normal, TextAnchor.MiddleLeft); var ss = S(11, muted, false, FontStyle.Normal, TextAnchor.MiddleLeft);
            var ks = S(12, faint, false, FontStyle.Normal, TextAnchor.MiddleRight);
            for (int i = 0; i < menu.items.Count; i++)
            {
                var it = menu.items[i]; var row = MenuRow(i);
                if (it == null) { Box(new Rect(row.x + 6, row.y + FlexMenu.Sep / 2, row.width - 12, 1), line, 0); continue; }
                float tx = row.x + (checks ? 26 : 10);
                if (it.header) { GUI.Label(new Rect(row.x + 10, row.y + 2, row.width - 20, row.height - 2), it.title, hs); continue; }
                if (i == menuHover && it.enabled) Box(row, sel, 7);
                if (it.on) GUI.Label(new Rect(row.x + 6, row.y, 18, FlexMenu.Row), "✓", S(13, accent, false, FontStyle.Bold, TextAnchor.MiddleCenter));
                var st = it.enabled ? ts : off; float tw = st.CalcSize(new GUIContent(it.title)).x;
                GUI.Label(new Rect(tx, row.y, row.width - (tx - row.x) - 8, FlexMenu.Row), it.title, st);
                if (it.badge != null)
                {
                    var b = new Rect(tx + tw + 8, row.y + 5, ss.CalcSize(new GUIContent(it.badge)).x + 14, 18);
                    Box(b, new Color(accent.r, accent.g, accent.b, 0.16f), 9); GUI.Label(b, it.badge, S(11, accent, false, FontStyle.Normal, TextAnchor.MiddleCenter));
                }
                if (it.sub != null) GUI.Label(new Rect(tx, row.y + 22, row.width - (tx - row.x) - 8, 18), it.sub, ss);
                if (menu.numbered && it.enabled) GUI.Label(new Rect(row.xMax - 26, row.y, 18, FlexMenu.Row), (++n).ToString(), ks);
            }
        }

        void AddFiles(IEnumerable<string> paths)
        {
            foreach (var p in paths)
            {
                if (LiveAgent.IsObjectRef(p)) { if (!attach.Contains(p)) attach.Add(p); continue; }
                string full; try { full = Path.GetFullPath(p); } catch { continue; }   // not a path (Windows throws on odd characters): skip it
                if ((File.Exists(full) || Directory.Exists(full)) && !attach.Contains(full)) attach.Add(full);
            }
            Repaint();
        }

        void Body()
        {
            var e = Event.current;
            // a rewound request's text goes back into the input of the window it was rewound in
            if (LiveAgent.Unsent is string back && (back.Length > 0 || LiveAgent.UnsentFiles?.Count > 0) && (lastUsed == this || lastUsed == null))
            {
                LiveAgent.Unsent = null; input = input.Length == 0 ? back : back.Length == 0 ? input : input + "\n" + back; releaseInput = true;
                if (LiveAgent.UnsentFiles != null) { foreach (var f in LiveAgent.UnsentFiles) if (!attach.Contains(f)) attach.Add(f); LiveAgent.UnsentFiles = null; }
            }
            if (e.type == EventType.MouseMove || e.type == EventType.MouseLeaveWindow) Repaint();
            if (Paint) lastPaint = EditorApplication.timeSinceStartup;
            float W = position.width, H = position.height;
            Box(new Rect(0, 0, W, H), bg, 0);
            // a new FlexLab: a bar at the very top until it is updated
            if (FlexUpdate.Available != null || FlexUpdate.Updating)
            {
                var bar = new Rect(0, 0, W, 32);
                Box(bar, new Color(accent.r, accent.g, accent.b, 0.16f), 0);
                GUI.Label(new Rect(12, 7, W - 120, 18), FlexUpdate.Updating ? "Updating FlexLab…" : FlexUpdate.AfterPlay ? "FlexLab updates when Play ends" : "FlexLab update", new GUIStyle(sSideTitle) { fontSize = 12 });
                if (!FlexUpdate.Updating && !FlexUpdate.AfterPlay && Pill(new Rect(W - 96, 4, 86, 24), "Update", true)) FlexUpdate.Update();
                GUI.BeginGroup(new Rect(0, 32, W, H - 32)); H -= 32;
                try { Rest(W, H); } finally { GUI.EndGroup(); }
                return;
            }
            Rest(W, H);
        }

        void Rest(float W, float H)
        {

            var problem = LiveAgent.Problem;
            if (problem != null) { Setup(new Rect(0, 0, W, H), problem); return; }

            var e = Event.current;
            // Room for both: the list slides in from the left and pushes the chat right, like a wall moving (it never covers the
            // chat); closed, the chat takes the full width again. The chat keeps its text width and only moves aside while it slides.
            // Too narrow for both: the chat takes the window and the list slides in over it until a chat is picked (click outside, Esc).
            bool narrow = narrowNow = W < SideMin + ChatMin;
            if (!narrow) drawer = false;
            bool open = narrow ? drawer : chatsOpen;
            float sw = narrow ? Mathf.Min(SideWidth(W), W - 48) : SideWidth(W);
            float p = Slide(open);
            var sideR = new Rect(-(1 - p) * sw, 0, sw, H);
            if (narrow && drawer && e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) { drawer = false; e.Use(); }
            // the divider takes its clicks before the list and the chat under it
            int divId = GUIUtility.GetControlID(FocusType.Passive);
            var handle = new Rect(sw - 4, 0, 8, H);
            bool divOn = !narrow && p >= 1;
            if (divOn && e.type != EventType.Repaint) Divider(divId, handle, sw, W, H);

            // the chat doesn't take clicks under the list: for the chat the pointer is far away. The event keeps its type — a
            // control's id counts the controls drawn before it, and a chat drawn for a "Used" press made other ids than for the
            // release, so the list's own buttons ("+", hide) got one id on the press and another on the release and never fired
            var mouse = e.mousePosition;
            bool block = p > 0 && (e.isMouse || e.type == EventType.ScrollWheel || e.type == EventType.ContextClick) && GUIUtility.hotControl == 0 && (narrow || sideR.Contains(mouse));
            // over the chat, a press outside the list closes it (decided before the chat draws: the chat's fields take the press)
            bool outside = narrow && p > 0 && e.type == EventType.MouseDown && !sideR.Contains(mouse);
            if (block) e.mousePosition = new Vector2(-100000, -100000);
            float x = p * sw;   // the list pushes the chat aside (a narrow window: the chat slides partly out on the right, not covered)
            wrapW = !narrow && Sliding ? W - sw : 0;
            ChatText.Preview = ShowPreview;
            var mainR = new Rect(x, 0, narrow ? W : W - x, H); Rect prevR = default;
            if (previewPath != null)
            {   // a file opened from the chat: beside it on a wide window, over it on a narrow one
                float pw = mainR.width >= 760 ? Mathf.Round(Mathf.Clamp(mainR.width * 0.45f, 340, mainR.width - 420)) : mainR.width;
                prevR = new Rect(mainR.xMax - pw, 0, pw, H); mainR.width -= pw < mainR.width ? pw : 0;
            }
            try { if (previewPath == null || prevR.width < W - x) Main(mainR, open && !narrow); } finally { wrapW = 0; if (block) e.mousePosition = mouse; }
            if (previewPath != null && !block) PreviewPane(prevR);
            else if (previewPath != null) { e.mousePosition = new Vector2(-100000, -100000); PreviewPane(prevR); e.mousePosition = mouse; }
            if (outside) { drawer = false; e.Use(); }
            if (p <= 0) return;
            if (narrow) Box(new Rect(sideR.xMax, 0, W - sideR.xMax, H), new Color(0, 0, 0, 0.25f * p), 0);
            Sidebar(sideR, narrow);
            Box(new Rect(sideR.xMax - 1, 0, 1, H), line, 0);
            if (divOn && e.type == EventType.Repaint) Divider(divId, handle, sw, W, H);
        }

        // ── chat list ──
        void Sidebar(Rect r, bool full)
        {
            var e = Event.current;
            Box(r, side, 0);
            if (IconButton(new Rect(r.x + 8, 8, 26, 26), IconSidebar, "Hide chats")) ShowChats(false);
            GUI.Label(new Rect(r.x + 40, 0, r.width - 80, Header), "Chats", sTitle);
            if (IconButton(new Rect(r.xMax - 34, 8, 26, 26), IconPlus, "New chat")) { NewChat(); if (full) drawer = false; }

            var cur = Chat;
            var archivedCount = LiveAgent.Archived.Count; var other = LiveAgent.OtherBranches;
            if (showArchived && archivedCount == 0) showArchived = false;
            if (showOther && other.Count == 0) showOther = false;
            var chats = showArchived ? LiveAgent.Archived : showOther ? other : LiveAgent.ChatsFor(cur);
            // at the bottom: "Other branches (N)" (chats started on other git branches) and "Archived (N)"; inside one of them, "← Back to chats"
            var feet = new List<(string label, Action click)>();
            if (showArchived || showOther) feet.Add(("←  Back to chats", () => { showArchived = showOther = false; }));
            else
            {
                if (other.Count > 0) feet.Add(($"Other branches ({other.Count})", () => showOther = true));
                if (archivedCount > 0) feet.Add(($"Archived ({archivedCount})", () => showArchived = true));
            }
            float foot = feet.Count * 30 + (feet.Count > 0 ? 4 : 0);
            var area = new Rect(r.x, Header + 2, r.width, r.height - Header - 2 - foot);
            for (int k = 0; k < feet.Count; k++)
            {
                var fr = new Rect(r.x + 6, r.yMax - foot + 2 + k * 30, r.width - 12, 28);
                bool fh = Over(fr); if (fh) Box(fr, hover, 7);
                var fs = new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleLeft, normal = { textColor = fh ? text : muted } };
                GUI.Label(new Rect(fr.x + 10, fr.y, fr.width - 10, fr.height), feet[k].label, fs);
                if (e.type == EventType.MouseDown && e.button == 0 && fh) { feet[k].click(); sideScroll = Vector2.zero; e.Use(); }
            }
            var rows = TreeRows(chats, cur);
            // like Claude's list: date sections (Today, Yesterday, This week, Older), one line per chat, forks as a tree under
            // their chat (a fold arrow on the left, a thin guide line), a pulsing dot while it works, a steady one when it waits for you
            const float RowH = 30, SecH = 28, Step = 14;
            string Section(TreeRow x)
            {
                var d = new DateTime(x.chat.updated).Date; var today = DateTime.Now.Date;
                return d == today ? "Today" : d == today.AddDays(-1) ? "Yesterday" : d > today.AddDays(-7) ? "This week" : "Older";
            }
            var secs = new string[rows.Count]; string lastSec = null;
            for (int i = 0; i < rows.Count; i++) if (rows[i].depth == 0) { var sx = Section(rows[i]); if (sx != lastSec) secs[i] = lastSec = sx; }
            float total = 8; for (int i = 0; i < rows.Count; i++) total += RowH + (secs[i] != null ? SecH : 0);
            float vw = area.width - (total > area.height ? 16 : 0);
            sideScroll = GUI.BeginScrollView(area, sideScroll, new Rect(0, 0, vw, total), false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            float ry = 2;
            for (int i = 0; i < rows.Count; i++)
            {
                if (secs[i] != null)
                {
                    GUI.Label(new Rect(16, ry + 8, vw - 24, 16), secs[i], new GUIStyle(sSideSub) { fontSize = 11, fontStyle = FontStyle.Bold, normal = { textColor = faint } });
                    ry += SecH;
                }
                var c = rows[i].chat; int depth = rows[i].depth; bool child = depth > 0;
                var row = new Rect(6, ry, vw - 12, RowH - 2); ry += RowH;
                bool hov = Over(row), selected = c == cur, running = LiveAgent.BusyIn(c);
                Box(row, selected ? sel : hov ? hover : Color.clear, 7);
                float tx = row.x + 10 + depth * Step;
                // the tree: a guide line for each level, the fold arrow left of a chat that has forks
                for (int d = 1; d <= depth; d++) Box(new Rect(row.x + 10 + (d - 1) * Step + 6, row.y - 2, 1, RowH), new Color(line.r, line.g, line.b, 1), 0);
                if (rows[i].kids)
                {
                    var chev = new Rect(tx - 4, row.y + 4, 20, 20);
                    bool ch = Over(chev); if (ch) Box(chev, sel, 5);
                    IconChevron(new Rect(chev.x + 1, chev.y + 1, 18, 18), ch || selected ? text : muted, rows[i].open);
                    if (e.type == EventType.MouseDown && e.button == 0 && ch)
                    {
                        if (!collapsed.Remove(c.id)) collapsed.Add(c.id);
                        EditorPrefs.SetString("FlexLab.Live.AgentCollapsed", string.Join(",", collapsed)); e.Use();
                    }
                }
                tx += rows[i].kids || child ? 18 : 0;
                float right = running || NeedsYou(c) && !hov ? 22 : hov && renaming != c.id && !running ? 30 : 8;
                if (hov && renaming != c.id && !running)
                {   // "…" — rename, fork, open in a new window, archive, delete
                    var dots = new Rect(row.xMax - 28, row.y + 4, 22, 20);
                    bool dh = Over(dots); if (dh) Box(dots, sel, 6);
                    for (int d = -1; d <= 1; d++) Box(new Rect(dots.center.x + d * 4.5f - 1.25f, dots.center.y - 1.25f, 2.5f, 2.5f), dh ? text : muted, 1.25f);
                    if (e.type == EventType.MouseDown && e.button == 0 && dots.Contains(e.mousePosition)) { ChatMenu(c); e.Use(); }
                }
                var title = child ? c.Title.TrimStart('↳', ' ') : c.Title;
                var ts = new GUIStyle(sSideTitle) { normal = { textColor = selected || hov ? text : child ? muted : text } };
                float tw = row.xMax - right - tx;
                if (renaming == c.id)
                {
                    if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)) { LiveAgent.Rename(c, renameText); renaming = null; e.Use(); }
                    else if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) { renaming = null; e.Use(); }
                    else if (e.type == EventType.MouseDown && !row.Contains(e.mousePosition)) { LiveAgent.Rename(c, renameText); renaming = null; }
                    if (renaming != null)
                    {
                        var fr = new Rect(tx - 4, row.y + 4, row.xMax - tx - 2, 20);
                        Box(fr, field, 5); Frame(fr, accent, 5);
                        GUI.SetNextControlName("chatRename");
                        renameText = EditorGUI.TextField(new Rect(fr.x + 5, fr.y + 2, fr.width - 10, 16), renameText, sSideTitle);
                        if (GUI.GetNameOfFocusedControl() != "chatRename") EditorGUI.FocusTextInControl("chatRename");
                    }
                }
                else
                {
                    var tip = c.Title + "\n" + (running ? (LiveAgent.NowIn(c) ?? "working") + "…" : When(c.updated)) + (showOther && c.branch != null ? " · " + c.branch : "");
                    GUI.Label(new Rect(tx, row.y + 6, tw, 17), new GUIContent(Fit(title, ts, tw), tip), ts);
                }
                if (running) { float a = 0.55f + 0.45f * Mathf.Sin((float)EditorApplication.timeSinceStartup * 5); Box(new Rect(row.xMax - 15, row.y + 11, 7, 7), new Color(accent.r, accent.g, accent.b, a), 3.5f); }
                else if (!hov && NeedsYou(c)) Box(new Rect(row.xMax - 16, row.y + 10, 8, 8), accent, 4);   // waits for the person: a steady accent dot

                if (e.type == EventType.MouseDown && hov && renaming != c.id)
                {
                    if (e.button == 1) { ChatMenu(c); e.Use(); }
                    else if (e.button == 0)
                    {
                        if (e.clickCount == 2) { renaming = c.id; renameText = c.Title; }
                        else if (e.command || e.control) OpenInNewWindow(c);   // Cmd/Ctrl+click: in a window of its own
                        else { ShowChat(c); stick = true; if (full) drawer = false; focusInput = true; }
                        e.Use();
                    }
                }
            }
            GUI.EndScrollView();
        }

        bool showArchived, showOther;
        const float Indent = 24;
        HashSet<string> collapsedSet; string lastCur;
        HashSet<string> collapsed => collapsedSet ??= new HashSet<string>(EditorPrefs.GetString("FlexLab.Live.AgentCollapsed", "").Split(',').Where(x => x.Length > 0));
        struct TreeRow { public LiveAgent.Chat chat; public int depth; public bool kids, open; }

        /// The list as a tree, like Claude Code's session list: a chat, then its forks right under it (a fork of a fork further in).
        /// A fork whose chat isn't in this list (deleted, archived, still empty) is top-level here. Chats newest first by their
        /// branch's latest activity; forks in the order they were made.
        List<TreeRow> TreeRows(List<LiveAgent.Chat> chats, LiveAgent.Chat cur)
        {
            var byId = new Dictionary<string, LiveAgent.Chat>(); foreach (var c in chats) byId[c.id] = c;
            var kids = new Dictionary<string, List<LiveAgent.Chat>>();
            var roots = new List<LiveAgent.Chat>();
            foreach (var c in chats)
                if (c.parent != null && c.parent != c.id && byId.ContainsKey(c.parent)) { if (!kids.TryGetValue(c.parent, out var l)) kids[c.parent] = l = new List<LiveAgent.Chat>(); l.Add(c); }
                else roots.Add(c);
            foreach (var l in kids.Values) l.Sort((a, b) => string.CompareOrdinal(a.id, b.id));
            // the open chat changed (a new fork, say): open the branches above it
            if (cur != null && cur.id != lastCur)
            {
                lastCur = cur.id; bool changed = false; var up = new HashSet<string>();
                for (var p = cur.parent; p != null && up.Add(p) && byId.TryGetValue(p, out var pc); p = pc.parent) changed |= collapsed.Remove(p);
                if (changed) EditorPrefs.SetString("FlexLab.Live.AgentCollapsed", string.Join(",", collapsed));
            }
            var latest = new Dictionary<string, long>();
            long Latest(LiveAgent.Chat c, int depth)
            {
                if (latest.TryGetValue(c.id, out var t)) return t;
                t = c.updated; latest[c.id] = t;
                if (depth < 64 && kids.TryGetValue(c.id, out var l)) foreach (var k in l) t = Math.Max(t, Latest(k, depth + 1));
                return latest[c.id] = t;
            }
            roots.Sort((a, b) => Latest(b, 0).CompareTo(Latest(a, 0)));
            var rows = new List<TreeRow>(); var seen = new HashSet<string>();
            void Add(LiveAgent.Chat c, int depth)
            {
                if (!seen.Add(c.id)) return;
                bool has = kids.TryGetValue(c.id, out var l), open = !collapsed.Contains(c.id);
                rows.Add(new TreeRow { chat = c, depth = depth, kids = has, open = open });
                if (has && open) foreach (var k in l) Add(k, Math.Min(depth + 1, 6));
            }
            foreach (var r in roots) Add(r, 0);
            return rows;
        }

        void ChatMenu(LiveAgent.Chat c)
        {
            var m = new FlexMenu();
            m.AddItem(new GUIContent("Rename"), false, () => { renaming = c.id; renameText = c.Title; Repaint(); });
            m.AddItem(new GUIContent("Open in new window"), false, () => OpenInNewWindow(c));
            if (string.IsNullOrEmpty(c.session) || LiveAgent.BusyIn(c)) m.AddDisabledItem(new GUIContent("Open in Claude"));
            else m.AddItem(new GUIContent("Open in Claude"), false, () => OpenInClaudeApp(c));
            if (c.Empty) m.AddDisabledItem(new GUIContent("Fork"));
            else m.AddItem(new GUIContent("Fork"), false, () => LiveAgent.Fork(c));
            if (LiveAgent.BusyIn(c)) m.AddDisabledItem(new GUIContent("Archive"));
            else
            {
                int forks = LiveAgent.Branch(c).Count - 1;
                m.AddItem(new GUIContent((c.archived ? "Unarchive" : "Archive") + (forks > 0 ? $" + {forks} fork{(forks > 1 ? "s" : "")}" : "")), false, () => LiveAgent.Archive(c, !c.archived));
            }
            m.AddSeparator("");
            if (LiveAgent.BusyIn(c)) m.AddDisabledItem(new GUIContent("Delete"));
            else m.AddItem(new GUIContent("Delete"), false, () =>
            {
                if (EditorUtility.DisplayDialog("Delete chat?", $"“{c.Title}” — for good. Project changes stay." + (LiveAgent.ForksOf(c).Count > 0 ? " Forks stay." : ""), "Delete", "Cancel")) LiveAgent.Delete(c);
            });
            m.ShowAsContext();
        }

        void NewChat() { ShowChat(LiveAgent.NewChat(Chat)); input = ""; stick = true; focusInput = true; GUI.FocusControl(null); }

        static string When(long ticks)
        {
            var t = new DateTime(ticks); var d = DateTime.Now.Date;
            if (t.Date == d) return "today, " + t.ToString("HH:mm");
            if (t.Date == d.AddDays(-1)) return "yesterday, " + t.ToString("HH:mm");
            return t.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);
        }

        // ── conversation ──
        enum B { Me, Ai, Steps, Error, Done, Busy, Empty, Plan, Files, Permit, Live, New }
        static readonly string[] Spark = { "·", "✢", "✳", "✶", "✻", "✽", "✻", "✶", "✳", "✢" };
        internal static readonly Regex Took = new(@"^\d+ (s|min \d+ s)$");
        internal static bool Stopped(LiveAgent.Line l) => l.kind == LiveAgent.Kind.Error && (l.text ?? "").StartsWith("Stopped.");
        struct Block { public B type; public int a, b; public float h, gap; public bool open, acts, done; public string key; }

        void Main(Rect r, bool sideOn)
        {
            var chat = Chat;
            // shown here while Unity is in front: this chat's question or permission card counts as seen
            if (Paint && UnityEditorInternal.InternalEditorUtility.isApplicationActive) MarkSeen(chat);
            // header
            float tx = r.x + 16;
            if (!sideOn)
            {
                if (IconButton(new Rect(r.x + 8, 8, 26, 26), IconSidebar, "Show chats")) ShowChats(true);
                if (anyWaits && LiveAgent.ChatsFor(chat).Any(c => c != chat && NeedsYou(c))) Box(new Rect(r.x + 27, 9, 8, 8), accent, 4);   // another chat waits for you
                tx = r.x + 42;
            }
            // in Play the recorder runs (a blinking red dot, like a camera's REC): "Clip 20 s" pauses the game and opens its last 20 s
            // in Replay to paint over what's wrong; after Play the last clip reopens
            float catchW = 0;
            if (FlightRecorder.ShowButton)
            {
                // it lights and blinks only while it records (in Play, not paused); paused or after Play it is the quiet "Last clip"
                bool playing = EditorApplication.isPlaying && !EditorApplication.isPaused, live = EditorApplication.isPlaying || FlightRecorder.Fresh;
                var label = playing ? "Replay" : "Last replay";
                var cs = new GUIStyle(sStep) { fontSize = 12, alignment = TextAnchor.MiddleLeft, normal = { textColor = text } };
                catchW = cs.CalcSize(new GUIContent(label)).x + 34;
                var cr = new Rect(r.xMax - 42 - catchW, 9, catchW, 24);
                bool hv = cr.Contains(Event.current.mousePosition);
                Box(cr, hv ? hover : field, ButtonRadius);
                if (playing) Frame(cr, new Color(accent.r, accent.g, accent.b, 0.55f), ButtonRadius);
                var dot = new Rect(cr.x + 11, cr.y + 8, 8, 8);
                bool on = !playing || (EditorApplication.timeSinceStartup % 1.2) < 0.7;
                if (on) Box(dot, playing ? bad : muted, 4);
                GUI.Label(new Rect(dot.xMax + 7, cr.y, cr.width - 26, cr.height), new GUIContent(label), cs);
                if (playing) recBlink = true;
                if (Event.current.type == EventType.MouseDown && Event.current.button == 0 && hv)
                { ReplayWindow.ForMcp = false; if (live) FlightRecorder.Catch(); else ReplayWindow.Open(); Event.current.Use(); }
                catchW += 8;
            }
            // "Open in Claude": the conversation goes on in the Claude desktop app (and comes back here when the chat is used again)
            if (!string.IsNullOrEmpty(chat.session) && !LiveAgent.BusyIn(chat))
            {
                var os = new GUIStyle(sStep) { fontSize = 12, alignment = TextAnchor.MiddleCenter, normal = { textColor = text } };
                const string label = "Open in Claude";
                float ow = os.CalcSize(new GUIContent(label)).x + 22;
                var or = new Rect(r.xMax - 42 - catchW - ow, 9, ow, 24);
                if (or.x - tx >= 90)   // a narrow window: the title keeps its room (the chat's menu has the same item)
                {
                    bool hv = or.Contains(Event.current.mousePosition);
                    Box(or, hv ? hover : field, ButtonRadius);
                    GUI.Label(or, new GUIContent(label, "Go on with this chat in the Claude app; what's said there shows here when you come back"), os);
                    if (Event.current.type == EventType.MouseDown && Event.current.button == 0 && hv) { OpenInClaudeApp(chat); Event.current.Use(); }
                    catchW += ow + 8;
                }
            }
            GUI.Label(new Rect(tx, 0, r.xMax - 42 - catchW - tx, Header), Fit(chat.Title, sTitle, r.xMax - 42 - catchW - tx), sTitle);
            var commit = new Rect(r.xMax - 34, 8, 26, 26);   // no "+" here: the chat list has it
            if (IconButton(commit, IconCommit, FlexGit.CanSave ? "Commit" : "Commit — host only")) PopupWindow.Show(commit, new CommitPopup());
            Box(new Rect(r.x, Header, r.width, 1), line, 0);

            // the input at the bottom — its height follows the text
            float lw = wrapW > 0 ? Mathf.Min(wrapW, r.width) : r.width;
            float boxW = Mathf.Min(lw - 24, MaxW), boxX = r.x + (r.width - boxW) / 2;
            float lineH = sInput.lineHeight + 2;
            float th = Mathf.Clamp(sInput.CalcHeight(new GUIContent(input + " "), boxW - InL - InR), lineH, Mathf.Max(lineH, Mathf.Min(260, r.height * 0.45f)));
            float attH = attach.Count > 0 || ScenePins.Marks.Count > 0 ? 64 : 0, selH = SkillMatches().Count > 0 || Mentions().Count > 0 || NewSelection().Count > 0 ? 28 : 0;
            float boxH = 10 + selH + attH + Mathf.Max(th, 30) + 10;
            var box = new Rect(boxX, r.yMax - 10 - BarH - boxH, boxW, boxH);

            var err = LiveAgent.LastError;
            bool showErr = err != null && err != dismissedErr && !LiveAgent.Busy;
            bool showCompact = !showErr && LiveAgent.CompactWorth(chat) && chat.id + chat.doneAt != dismissedCompact;
            float chipH = showErr ? ChipH(ErrText(err), boxW) : showCompact ? ChipH(CompactText(chat), boxW) : 0;
            float errH = chipH > 0 ? chipH + 6 : 0;
            float tasksH = Tasks(new Rect(boxX, Header + 6, boxW, 0), chat, false);
            if (tasksH > 0) Tasks(new Rect(boxX, Header + 6, boxW, tasksH), chat, true);
            float top = Header + 1 + (tasksH > 0 ? tasksH + 10 : 0);
            var area = new Rect(r.x, top, r.width, box.y - 8 - top - errH);
            Messages(area, chat);
            if (showErr) ErrorChip(new Rect(boxX, box.y - errH, boxW, chipH), err);
            if (showCompact) CompactChip(new Rect(boxX, box.y - errH, boxW, chipH), chat);
            if (LiveAgent.OnBranch(chat) || LiveAgent.BusyIn(chat)) Composer(box, th, attH, selH, chat);
            else
            {   // a chat started on another git branch: read only — its work and files belong to that branch
                var ro = new Rect(boxX, r.yMax - 12 - 46, boxW, 46);
                Box(ro, new Color(field.r, field.g, field.b, 0.5f), 14); Frame(ro, line, 14);
                GUI.Label(new Rect(ro.x + 16, ro.y, ro.width - 32, ro.height), $"On another branch: {chat.branch}",
                    new GUIStyle(sInput) { alignment = TextAnchor.MiddleLeft, wordWrap = true, normal = { textColor = muted } });
            }
        }

        // ── a file beside the chat, like Claude Code's side panel: Markdown as it reads, code with colours; Open = the code editor ──
        [SerializeField] string previewPath; [SerializeField] int previewLine; Vector2 previewScroll; string previewText, previewFor; DateTime previewAt; Texture2D previewTex;
        static readonly HashSet<string> TextExt = new(StringComparer.OrdinalIgnoreCase) { ".md", ".txt", ".cs", ".js", ".ts", ".json", ".shader", ".hlsl", ".cginc", ".uss", ".uxml", ".xml", ".yaml", ".yml", ".asmdef", ".py", ".sh", ".log", ".csv", ".ini", ".cfg", ".toml", ".lua", ".luau", ".html", ".css" };
        static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".tga", ".bmp", ".gif" };
        /// What the side panel shows of a file: "text", "img", or null (not shown there). For the chat as a page too.
        internal static string PreviewKind(string path)
        {
            var ext = Path.GetExtension(path ?? "");
            return string.IsNullOrEmpty(path) || !File.Exists(path) ? null : ImageExt.Contains(ext) ? "img" : TextExt.Contains(ext) ? "text" : null;
        }
        bool ShowPreview(string path, int line)
        {
            var ext = Path.GetExtension(path);
            if (!TextExt.Contains(ext) && !ImageExt.Contains(ext) || !File.Exists(path)) return false;
            previewPath = path; previewLine = line; previewFor = null; picZoom = 1; picPan = Vector2.zero; Repaint(); return true;
        }
        // the picture in the pane: 1 = fits the pane; the wheel zooms around the cursor, dragging moves it when zoomed in,
        // a double click switches between fit and 2×
        float picZoom = 1; Vector2 picPan; bool picDragging;
        void ZoomBy(float k, Vector2 at, Rect ir)
        {
            var nz = Mathf.Clamp(picZoom * k, 1, 8); k = nz / picZoom;
            picPan = (picPan - (at - ir.center)) * k + (at - ir.center);   // the point under the cursor stays put
            picZoom = nz; if (picZoom <= 1.001f) picPan = Vector2.zero; Repaint();
        }
        void ZoomPicture(Rect ir, Event e)
        {
            if (!previewTex) return;
            float fit = Mathf.Min(ir.width / previewTex.width, ir.height / previewTex.height);
            var size = new Vector2(previewTex.width, previewTex.height) * fit * picZoom;
            // keep the picture covering the pane where it can (no running off into empty space)
            float mx = Mathf.Max(0, (size.x - ir.width) / 2), my = Mathf.Max(0, (size.y - ir.height) / 2);
            picPan = new Vector2(Mathf.Clamp(picPan.x, -mx, mx), Mathf.Clamp(picPan.y, -my, my));
            var dr = new Rect(ir.center + picPan - size / 2, size);
            GUI.BeginClip(ir);
            GUI.DrawTexture(new Rect(dr.x - ir.x, dr.y - ir.y, dr.width, dr.height), previewTex, ScaleMode.StretchToFill);
            GUI.EndClip();
            bool over = ir.Contains(e.mousePosition);
            if (over && e.type == EventType.ScrollWheel) { ZoomBy(e.delta.y > 0 ? 1 / 1.15f : 1.15f, e.mousePosition, ir); e.Use(); return; }
            if (over && e.type == EventType.MouseDown && e.button == 0 && e.clickCount == 2) { if (picZoom > 1.01f) { picZoom = 1; picPan = Vector2.zero; } else ZoomBy(2, e.mousePosition, ir); e.Use(); return; }
            if (picZoom > 1.001f)
            {   // zoomed in: dragging moves the picture (zoomed out, dragging takes the file out as before)
                EditorGUIUtility.AddCursorRect(ir, MouseCursor.Pan);
                if (over && e.type == EventType.MouseDown && e.button == 0) { picDragging = true; e.Use(); }
                else if (picDragging && e.type == EventType.MouseDrag) { picPan += e.delta; e.Use(); Repaint(); }
                else if (picDragging && e.rawType == EventType.MouseUp) { picDragging = false; e.Use(); }
                if (e.type == EventType.ContextClick || e.type == EventType.MouseDown && e.button == 1) Picture(ir, previewPath);
            }
            else Picture(ir, previewPath);   // drag it out, right click to copy
        }

        void PreviewPane(Rect r)
        {
            var e = Event.current;
            Box(r, bg, 0); Box(new Rect(r.x, 0, 1, r.height), line, 0);
            if (!File.Exists(previewPath)) { previewPath = null; return; }
            // header: the name, its folder, Open and close
            const float Hh = 44;
            GUI.Label(new Rect(r.x + 14, 6, r.width - 110, 18), Fit(Path.GetFileName(previewPath), sTitle, r.width - 110), new GUIStyle(sTitle) { fontSize = 13 });
            var dir = Path.GetDirectoryName(previewPath)?.Replace('\\', '/') ?? "";
            GUI.Label(new Rect(r.x + 14, 24, r.width - 110, 16), Fit(dir, sMuted, r.width - 110), new GUIStyle(sMuted) { fontSize = 11 });
            if (Pill(new Rect(r.xMax - 92, 10, 52, 22), "Open", false))
            {
                var a = previewPath.StartsWith("Assets/") || previewPath.StartsWith("Packages/") ? AssetDatabase.LoadMainAssetAtPath(previewPath) : null;
                if (a != null) AssetDatabase.OpenAsset(a, previewLine > 0 ? previewLine : -1);
                else UnityEditorInternal.InternalEditorUtility.OpenFileAtLineExternal(Path.GetFullPath(previewPath), previewLine > 0 ? previewLine : -1);
            }
            if (IconButton(new Rect(r.xMax - 34, 10, 22, 22), IconClose, "Close") || e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape && r.Contains(e.mousePosition))
            { previewPath = null; previewTex = null; if (e.type == EventType.KeyDown) e.Use(); Repaint(); return; }
            Box(new Rect(r.x, Hh, r.width, 1), line, 0);
            var body = new Rect(r.x, Hh + 1, r.width, r.height - Hh - 1);
            var ext = Path.GetExtension(previewPath);
            if (ImageExt.Contains(ext))
            {
                if (previewFor != previewPath) { previewFor = previewPath; previewTex = new Texture2D(2, 2); try { previewTex.LoadImage(File.ReadAllBytes(previewPath)); } catch { } }
                var ir = new Rect(body.x + 12, body.y + 12, body.width - 24, body.height - 24 - 44);
                ZoomPicture(ir, e);
                // the bar under the picture: back to the chat, zoom out / in, fit
                const float Bh = 30; float by = body.yMax - Bh - 8;
                float pw = PillWidth("← Back to chat", 22);
                if (Pill(new Rect(body.x + 12, by, pw, Bh), "← Back to chat", false)) { previewPath = null; previewTex = null; Repaint(); return; }
                var zr = new Rect(body.xMax - 12 - 150, by, 150, Bh);
                Box(zr, field, 8);
                var zs = new GUIStyle(sChip) { alignment = TextAnchor.MiddleCenter, fontSize = 15 };
                if (GUI.Button(new Rect(zr.x, zr.y, 34, Bh), new GUIContent("−", "Zoom out"), zs)) ZoomBy(1 / 1.5f, ir.center, ir);
                GUI.Label(new Rect(zr.x + 34, zr.y, 48, Bh), Mathf.RoundToInt(picZoom * 100) + "%", new GUIStyle(sChip) { alignment = TextAnchor.MiddleCenter, fontSize = 12 });
                if (GUI.Button(new Rect(zr.x + 82, zr.y, 34, Bh), new GUIContent("+", "Zoom in"), zs)) ZoomBy(1.5f, ir.center, ir);
                if (GUI.Button(new Rect(zr.x + 116, zr.y, 34, Bh), new GUIContent("Fit"), new GUIStyle(zs) { fontSize = 12 })) { picZoom = 1; picPan = Vector2.zero; }
                return;
            }
            // the text, read again when the file changes on disk (the agent edits it while you look)
            var at = File.GetLastWriteTimeUtc(previewPath);
            if (previewFor != previewPath || at != previewAt)
            {
                bool first = previewFor != previewPath;
                previewFor = previewPath; previewAt = at;
                string raw; try { raw = File.ReadAllText(previewPath); } catch (Exception x) { raw = "Can't read it: " + x.Message; }
                if (raw.Length > 200_000) raw = raw.Substring(0, 200_000) + "\n… (cut: the file is longer)";
                bool md = ext.Equals(".md", StringComparison.OrdinalIgnoreCase);
                var lang = ext.TrimStart('.').ToLowerInvariant() switch { "cs" => "csharp", "js" => "js", "json" => "json", "asmdef" => "json", "sh" => "bash", "py" => "python", var x => x };
                previewText = md ? raw : "```" + lang + "\n" + raw.TrimEnd('\n', '\r') + "\n```";
                if (first) previewScroll = new Vector2(0, !md && previewLine > 1 ? Mathf.Max(0, (previewLine - 4) * ChatText.CodeLineH) : 0);
            }
            float tw = Mathf.Min(body.width - 32, MaxW), th = ChatText.Height(previewText, tw) + 32;
            previewScroll = GUI.BeginScrollView(body, previewScroll, new Rect(0, 0, body.width - 16, th), false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            ChatText.Draw(new Rect(16, 16, tw, th - 32), previewText);
            GUI.EndScrollView();
        }

        // ── the task list pinned above the chat while the agent works: ✓ done · ● now · ○ next.
        // It goes when the request ends (the list then shows under the answer); the header folds it. ──
        readonly TaskChecklist.View tasksView = new();
        /// Every task of the chat, pinned above it: finished ones fold into "✓ N done" (a click unfolds them), the one at work
        /// stands out, and what a request that is over didn't finish reads "needs your input" (it asked you) or "not done".
        float Tasks(Rect r, LiveAgent.Chat chat, bool draw)
        {
            var items = new List<TaskChecklist.Item>();
            int last = chat.lines.FindLastIndex(x => x.kind == LiveAgent.Kind.Plan);
            bool working = last >= 0 && LiveAgent.BusyIn(chat) && last > chat.lines.FindLastIndex(x => x.kind == LiveAgent.Kind.Me && !x.queued && !x.midRun);
            for (int i = 0; i < chat.lines.Count; i++)
            {
                var pl = chat.lines[i]; if (pl.kind != LiveAgent.Kind.Plan) continue;
                foreach (var x in (pl.text ?? "").Split('\n'))
                {
                    if (x.Length == 0) continue;
                    var k = x.IndexOf('|'); var st = k > 0 ? x.Substring(0, k) : ""; var tx = k > 0 ? x.Substring(k + 1) : x;
                    if (st == "in_progress" && !(working && i == last)) st = "pending";   // only the request at work has a current task
                    var pf = st == "completed" ? pl.proof?.FirstOrDefault(p => p.StartsWith(tx + "\u0001"))?.Split('\u0001')[1] : null;
                    items.Add(new TaskChecklist.Item { st = st, tx = tx, proof = pf, left = st != "completed" && !(working && i == last) });
                }
            }
            float h = TaskChecklist.Draw(r, items, tasksView, draw, position.height * 0.45f, fold: true, asks: Waits(chat) != null);   // it ended asking the person
            if (draw && GUI.changed) Repaint();
            return h;
        }

        float lastTotal; Rect downBtn;
        void Messages(Rect area, LiveAgent.Chat chat)
        {
            // scrolled up: a round ↓ at the bottom brings back the latest (taken before the messages under it see the click)
            bool down = !stick && lastTotal > area.height + 40;
            downBtn = new Rect(area.center.x - 17, area.yMax - 48, 34, 34);
            if (down && Event.current.type == EventType.MouseDown && Event.current.button == 0 && downBtn.Contains(Event.current.mousePosition))
            { scroll.y = lastTotal; stick = true; Event.current.Use(); Repaint(); }
            if (down) EditorGUIUtility.AddCursorRect(downBtn, MouseCursor.Link);
            if (ChatText.Selecting)
            {   // selecting text with the mouse near the top or bottom: the chat scrolls, faster the further out
                float my = Event.current.mousePosition.y, edge = 28, v = 0;
                if (my < area.y + edge) v = -Mathf.Min(40, (area.y + edge - my) * 0.6f);
                else if (my > area.yMax - edge) v = Mathf.Min(40, (my - (area.yMax - edge)) * 0.6f);
                if (v != 0 && Paint) { scroll.y = Mathf.Clamp(scroll.y + v, 0, Mathf.Max(0, lastTotal - area.height)); stick = false; }
                if (v != 0) Repaint();
            }
            try { MessagesIn(area, chat); }
            finally
            {
                if (down && Paint)
                {
                    bool hov = downBtn.Contains(Event.current.mousePosition);
                    Box(downBtn, hov ? hover : bg, ButtonRadius + 2); Frame(downBtn, line, ButtonRadius + 2);
                    GUI.Label(downBtn, "↓", new GUIStyle(sTitle) { fontSize = 16, alignment = TextAnchor.MiddleCenter, normal = { textColor = hov ? text : muted } });
                }
            }
        }

        /// The request this line belongs to has ended ("Done in …" or Stopped before the next message).
        internal static bool TurnEnded(List<LiveAgent.Line> lines, int i)
        {
            for (int k = i + 1; k < lines.Count; k++)
            {
                var x = lines[k];
                if (x.kind == LiveAgent.Kind.Me && !x.queued) return false;
                if (x.kind == LiveAgent.Kind.Done && Took.IsMatch(x.text ?? "") || Stopped(x)) return true;
            }
            return false;
        }

        void MessagesIn(Rect area, LiveAgent.Chat chat)
        {
            var lines = chat.lines; bool busyHere = LiveAgent.BusyIn(chat);
            float cw = Mathf.Min((wrapW > 0 ? Mathf.Min(wrapW, area.width) : area.width) - 40, MaxW - 16);
            // layout: blocks and their heights
            var blocks = new List<Block>();
            if (lines.Count == 0 && !busyHere) blocks.Add(new Block { type = B.Empty, h = Mathf.Max(80, area.height - 40) });
            // what came while the window was away: seen up to here while it has focus; a "New" line marks the rest when it comes back
            if (focusedWindow == this) seenCount[chat.id] = lines.Count;
            int newAt = newFrom.TryGetValue(chat.id, out var nf) && nf > 0 && nf < lines.Count ? nf : -1;
            for (int i = 0; i < lines.Count; i++)
            {
                var l = lines[i];
                if (newAt >= 0 && i >= newAt) { blocks.Add(new Block { type = B.New, a = i, h = 22, gap = 14 }); newAt = -1; }
                if (IsStep(l))
                {   // the steps between two pieces of text, like Claude Code: a row each, in order ("Read Player.cs", "Edited Player.cs +3 −1");
                    // a long run of them shows its last rows and one line for the earlier ones
                    int j = i; while (j + 1 < lines.Count && IsStep(lines[j + 1])) j++;
                    var key = chat.id + ":" + i; bool open = expanded.Contains(key);
                    bool done = j + 1 < lines.Count;   // the agent went on after these steps: they fold into one line, like Claude Code
                    blocks.Add(new Block { type = B.Steps, a = i, b = j, key = key, open = open, done = done, h = StepsH(chat.id, lines, i, StepsFrom(i, j, open, done), j, open, done, cw), gap = 8 });
                    i = j; continue;
                }
                switch (l.kind)
                {
                    case LiveAgent.Kind.Me:
                    {
                        var (bw, th, fh) = MeSize(l, cw);
                        th = MeShown(chat.id, i, th);
                        blocks.Add(new Block { type = B.Me, a = i, h = th + fh + 18 + 22, gap = 18 }); break;
                    }
                    case LiveAgent.Kind.Ai:
                    {
                        var (body, q, opts) = Question(l.text);
                        // the latest answer, not answered yet — the card is clickable (a step or the time line after it doesn't
                        // turn it off; if the agent still works, the answer reaches it right away, like a message typed then)
                        bool live = q != null && !lines.Skip(i + 1).Any(x => x.kind is LiveAgent.Kind.Me or LiveAgent.Kind.Ai);
                        float h = (body.Length > 0 ? ChatText.Height(body, cw) : 0) + (q != null ? CardH(q, opts, cw) + (body.Length > 0 ? 8 : 0) : 0);
                        // the turn's last answer gets Copy and Fork under it, like in Claude (not while that turn is still at work)
                        int nextMe = lines.FindIndex(i + 1, x => x.kind == LiveAgent.Kind.Me && !x.queued);
                        bool acts = !lines.Skip(i + 1).Take((nextMe < 0 ? lines.Count : nextMe) - i - 1).Any(x => x.kind == LiveAgent.Kind.Ai) && !(busyHere && nextMe < 0) && body.Length > 0;
                        blocks.Add(new Block { type = B.Ai, a = i, h = h + (acts ? 28 : 0), gap = 12, open = live, acts = acts }); break;
                    }
                    case LiveAgent.Kind.Plan: continue;   // every task list is pinned above the chat, not repeated in it
                    case LiveAgent.Kind.Error:
                        blocks.Add(Stopped(l) ? new Block { type = B.Done, a = i, h = 20, gap = 8 } : new Block { type = B.Error, a = i, h = TextH(l, sErr, cw - 40) + 36, gap = 10 }); break;
                    case LiveAgent.Kind.Files: continue;   // no changed-files card (like Claude Code: Rewind under the message instead)
                    default:
                        if ((l.text ?? "").StartsWith("Finished: ") && TurnEnded(lines, i)) continue;   // the pinned task list says it, with its ticks
                        blocks.Add(new Block { type = B.Done, a = i, h = 20, gap = 6 }); break;
                }
            }
            var partial = busyHere ? LiveAgent.PartialIn(chat) : null;   // the text being written now, as it streams
            if (!string.IsNullOrWhiteSpace(partial)) blocks.Add(new Block { type = B.Live, h = ChatText.Height(partial.Trim(), cw), gap = 12 });
            if (busyHere) blocks.Add(new Block { type = B.Busy, h = 22, gap = 10 });
            var asks = AgentPermission.For(chat.id);   // permission cards waiting for the person
            for (int k = 0; k < asks.Count; k++) blocks.Add(new Block { type = B.Permit, a = k, key = asks[k].id, h = PermitH(asks[k], cw), gap = 10 });

            float total = 14; foreach (var b in blocks) total += b.gap + b.h; total += 10;
            lastTotal = total;
            bool bar = total > area.height; float vw = area.width - (bar ? 16 : 0);
            float x0 = (vw - cw) / 2;

            // stick to the bottom until the person scrolls up
            var newSig = chat.id + lines.Count + LiveAgent.NowIn(chat) + busyHere + asks.Count + (partial?.Length ?? 0) + total;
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
                var l = b.type is B.Busy or B.Empty or B.Permit or B.Live or B.New ? null : lines[b.a];
                switch (b.type)
                {
                    case B.New:
                    {   // "New", between two wavy accent lines, like Claude Code
                        var ns = Sty(sStep, 12, muted); ns.alignment = TextAnchor.MiddleCenter;
                        float tw = ns.CalcSize(new GUIContent("New")).x + 24, mid = y + b.h / 2;
                        GUI.Label(new Rect(full.center.x - tw / 2, y, tw, b.h), "New", ns);
                        if (Paint)
                        {
                            Handles.color = new Color(accent.r, accent.g, accent.b, 0.75f);
                            Wave(full.x + 4, full.center.x - tw / 2, mid); Wave(full.center.x + tw / 2, full.xMax - 4, mid);
                            Handles.color = Color.white;
                        }
                        break;
                    }
                    case B.Empty:
                    {   // welcome: the atom, the name, one line of what it does
                        float cy = y + b.h / 2 - 70;
                        IconTube(new Rect(0, cy, vw, 56), accent, 52);
                        GUI.Label(new Rect(0, cy + 60, vw, 26), "FlexLab AI", new GUIStyle(sTitle) { fontSize = 20, alignment = TextAnchor.MiddleCenter });
                        var sub = new GUIStyle(sMuted) { fontSize = 12, alignment = TextAnchor.UpperCenter };
                        var hello = "Builds and tests mechanics in your game.";
                        GUI.Label(new Rect(x0, cy + 92, cw, sub.CalcHeight(new GUIContent(hello), cw) + 4), hello, sub);
                        break;
                    }
                    case B.Me:
                    {
                        var (bw, thFull, fh) = MeSize(l, cw);
                        var th = MeShown(chat.id, b.a, thFull); bool folds = th < thFull || thFull > MeFoldH(); var meKey = chat.id + ":me:" + b.a;
                        var r = new Rect(full.xMax - bw, y, bw, th + fh + 18);
                        Box(r, bubble, 14);
                        if (folds)
                        {   // a long message: a click on the bubble (not a drag that selects text) opens it to read and closes it again
                            var ev = Event.current;
                            if (ev.type == EventType.MouseDown && ev.button == 0 && r.Contains(ev.mousePosition)) meDown = ev.mousePosition;
                            if (ev.type == EventType.MouseUp && ev.button == 0 && r.Contains(ev.mousePosition) && meDown is Vector2 md && (md - ev.mousePosition).sqrMagnitude < 16)
                            { if (!expanded.Remove(meKey)) expanded.Add(meKey); meDown = null; Repaint(); }
                            EditorGUIUtility.AddCursorRect(r, MouseCursor.Link);
                        }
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
                                var ir = new Rect(tile.x + 4, tile.y + 4, 18, 18); if (ScenePins.IsRef(f)) MarkIcon(ir, ScenePins.KindOf(f), ScenePins.TintOf(f)); else if (LiveAgent.IsObjectRef(f)) IconObject(ir, accent); else if (Directory.Exists(f)) IconFolder(ir, muted); else IconFile(ir, muted);
                                GUI.Label(new Rect(tile.x + 6, tile.y + 26, w - 10, 18), Fit(nm, sChip, w - 10), sChip);
                            }
                            if (tex != null) Picture(tile, f);
                            else if (GUI.Button(tile, GUIContent.none, GUIStyle.none)) Reveal(f);
                            fx += w + 6;
                        }
                        if (th > 0 && th < thFull)
                        {   // folded: the first lines, fading out, and how to read the rest
                            GUI.BeginClip(new Rect(r.x + 12, r.y + 9 + fh, bw - 24, th));
                            ChatText.Draw(new Rect(0, 0, bw - 24, thFull), l.text, true);
                            GUI.EndClip();
                            for (int k = 0; k < 8; k++) Box(new Rect(r.x + 2, r.y + 9 + fh + th - 32 + k * 4, bw - 4, 4), new Color(bubble.r, bubble.g, bubble.b, (k + 1) / 9f), 0);
                            GUI.Label(new Rect(r.x + 12, r.yMax - 20, bw - 24, 16), "show all ⌄", new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleRight });
                        }
                        else if (th > 0)
                        {
                            ChatText.Draw(new Rect(r.x + 12, r.y + 9 + fh, bw - 24, th), l.text, true);
                            if (folds) GUI.Label(new Rect(r.x + 12, r.yMax - 18, bw - 24, 16), "show less ⌃", new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleRight });
                        }
                        if (l.send == "sending") { LiveAgent.StillSending(Chat, l); GUI.Label(new Rect(full.x, r.yMax + 2, full.xMax - full.x - 6, 14), "sending…", new GUIStyle(sSideSub) { alignment = TextAnchor.MiddleRight }); }
                        else if (l.send == "failed") FailedRow(new Rect(full.x, r.yMax + 4, full.xMax - full.x, 18), l);
                        else if (l.queued) GUI.Label(new Rect(full.x, r.yMax + 2, full.xMax - full.x - 6, 14), "queued", new GUIStyle(sSideSub) { alignment = TextAnchor.MiddleRight });
                        else MeActions(new Rect(full.x, r.yMax + 4, full.xMax - full.x, 18), b.a, l, busyHere);
                        break;
                    }
                    case B.Ai:
                    {   // its text as Claude Code shows it: no bubble, no avatar, the column's full width
                        var (body, q, opts) = Question(l.text);
                        float th = body.Length > 0 ? ChatText.Height(body, cw) : 0;
                        if (th > 0) ChatText.Draw(new Rect(full.x, y, cw, th), body);
                        if (q != null) Card(new Rect(full.x, y + th + (th > 0 ? 8 : 0), cw, CardH(q, opts, cw)), q, opts, b.open, chat);
                        if (b.acts) AiActions(new Rect(full.x, y + b.h - 22, cw, 18), b.a, body, busyHere);
                        break;
                    }
                    case B.Live:
                        ChatText.Draw(new Rect(full.x, y, cw, b.h), partial.Trim()); break;
                    case B.Plan:
                    {   // the agent's plan: ✓ done · ● now · ○ next
                        var r = new Rect(full.x, y, cw, b.h);
                        Box(r, new Color(hover.r, hover.g, hover.b, 0.6f), 8); Frame(r, line, 8);
                        float py = r.y + 7;
                        foreach (var item in l.text.Split('\n'))
                        {
                            if (item.Length == 0) continue;
                            var k = item.IndexOf('|'); var st = k > 0 ? item.Substring(0, k) : ""; var tx = k > 0 ? item.Substring(k + 1) : item;
                            bool done = st == "completed", now = st == "in_progress";
                            var ps = Sty(sStep, 12, done ? text : muted);
                            GUI.Label(new Rect(r.x + 10, py, 16, 20), done ? "✓" : now ? "●" : "○", Sty(sStep, 12, done ? green : now ? accent : faint));
                            // what proved it, quieter at the right ("not checked" stands out)
                            // how long it took (the proof only when it wasn't checked)
                            var proofOf = l.proof?.LastOrDefault(x => x.StartsWith(tx + "\u0001"))?.Substring(tx.Length + 1);
                            var secs = l.took?.LastOrDefault(x => x.StartsWith(tx + "\u0001"))?.Substring(tx.Length + 1);
                            bool unchecked_ = proofOf == "not checked" || proofOf != null && proofOf.EndsWith(" failing");
                            var pf = secs != null && int.TryParse(secs, out var sec) ? (sec >= 60 ? $"{sec / 60} min {sec % 60} s" : $"{sec} s") + (unchecked_ ? " · " + proofOf : "") : proofOf;
                            float pw = 0;
                            if (pf != null)
                            {
                                var fs = Sty(sStep, 11, unchecked_ ? warn : faint, TextAnchor.UpperRight);
                                pw = Mathf.Min(fs.CalcSize(new GUIContent(pf)).x + 4, r.width * 0.4f);
                                GUI.Label(new Rect(r.xMax - 10 - pw, py, pw, 20), new GUIContent(pf, TaskChecklist.ProofTip(proofOf)), fs);
                            }
                            float tw = r.width - 36 - (pw > 0 ? pw + 10 : 0);
                            GUI.Label(new Rect(r.x + 28, py, tw, 20), new GUIContent(Fit(tx, ps, tw), tx), ps);
                            py += 20;
                        }
                        break;
                    }
                    case B.Error:
                    {   // a failure says so plainly: a red card with what went wrong
                        Box(full, errBg, 10); Frame(full, new Color(bad.r, bad.g, bad.b, 0.45f), 10);
                        StatusMark(new Rect(full.x + 6, y + 5, 22, 22), bad, "!");
                        GUI.Label(new Rect(full.x + 32, y + 6, cw - 44, 20), "Error", new GUIStyle(sErr) { fontStyle = FontStyle.Bold });
                        EditorGUI.SelectableLabel(new Rect(full.x + 32, y + 28, cw - 40, b.h - 34), l.text.StartsWith("Failed: ") ? l.text.Substring(8) : l.text, sErr);
                        break;
                    }
                    case B.Done:
                    {   // the time a request took ("Done in 56 s"), Stopped, or a short note (a rewind)
                        bool took = Took.IsMatch(l.text ?? ""), stop = Stopped(l), fin = (l.text ?? "").StartsWith("Finished: ");
                        var ds = Sty(sStep, 12, fin ? text : sStep.normal.textColor);
                        var mark = new Rect(full.x, y + 4, 12, 12);
                        if (stop) Box(Center(mark, 9, 9), muted, 2);
                        else if (took || fin) GUI.Label(new Rect(full.x - 1, y, 14, 20), "✓", Sty(sStep, 12, green));
                        var dt = stop ? "Stopped" : took ? "Done in " + l.text : l.text;
                        float dx = stop || took || fin ? 18 : 0;
                        int pk = fin ? dt.LastIndexOf("  · ", StringComparison.Ordinal) : -1;
                        if (pk > 0)
                        {   // "Finished: task  · checks 3/3 pass": the proof after it, quieter ("not checked" stands out)
                            var pf = dt.Substring(pk + 4); dt = dt.Substring(0, pk);
                            var fs = Sty(sStep, 11, pf == "not checked" || pf.EndsWith(" failing") ? warn : faint);
                            float pw = Mathf.Min(fs.CalcSize(new GUIContent(pf)).x + 4, cw * 0.4f), tw = Mathf.Min(ds.CalcSize(new GUIContent(dt)).x + 2, cw - dx - pw - 10);
                            GUI.Label(new Rect(full.x + dx, y, tw, 20), new GUIContent(Fit(dt, ds, tw), dt), ds);
                            GUI.Label(new Rect(full.x + dx + tw + 10, y, pw, 20), new GUIContent(pf, TaskChecklist.ProofTip(pf)), fs);
                            break;
                        }
                        GUI.Label(new Rect(full.x + dx, y, cw - dx, 20), new GUIContent(Fit(dt, ds, cw - dx), dt), ds);
                        break;
                    }
                    case B.Files:
                    {   // what the request changed: open, see the diff, or put one file back
                        Box(full, hover, 10);
                        var rows = l.text.Split('\n');
                        GUI.Label(new Rect(full.x + 12, y + 5, cw - 24, 18), $"Changed {rows.Length} file{(rows.Length == 1 ? "" : "s")}", sStep);
                        var root = Autosave.Root; var project = Path.GetFullPath(".");
                        for (int k = 0; k < rows.Length; k++)
                        {
                            var t = rows[k].Split('\t'); if (t.Length < 2) continue;
                            var st = t[0]; var path = t[1]; float ry = y + 24 + k * 18;
                            var rel = path;   // drawn every repaint: a path Windows can't take (an old card with git's "quoted" name) must not break the chat
                            if (root.Length > 0) try { rel = Path.GetRelativePath(project, Path.Combine(root, path)).Replace('\\', '/'); } catch { }
                            var mark = st == "A" ? "+" : st == "D" ? "−" : st == "↶" ? "↶" : "•";
                            GUI.Label(new Rect(full.x + 12, ry, 14, 18), mark, sStep);
                            var nr = new Rect(full.x + 28, ry, cw - 120, 18);
                            var ns = new GUIStyle(sStep); if (Over(nr)) ns.normal.textColor = text;
                            EditorGUIUtility.AddCursorRect(nr, MouseCursor.Link);
                            if (GUI.Button(nr, new GUIContent(Fit(rel, ns, nr.width), "Open " + rel), ns))
                            {
                                var a = rel.StartsWith("Assets/") || rel.StartsWith("Packages/") ? AssetDatabase.LoadMainAssetAtPath(rel) : null;
                                if (a != null) AssetDatabase.OpenAsset(a); else EditorUtility.OpenWithDefaultApp(Path.Combine(root, path));
                            }
                            if (st == "↶") continue;
                            var dr = new Rect(full.xMax - 84, ry, 36, 18); var rr = new Rect(full.xMax - 44, ry, 34, 18);
                            EditorGUIUtility.AddCursorRect(dr, MouseCursor.Link); EditorGUIUtility.AddCursorRect(rr, MouseCursor.Link);
                            if (st != "A" && GUI.Button(dr, new GUIContent("diff"), sStep)) LiveAgent.ShowDiff(l, path);
                            if (Paint) IconRewind(new Rect(rr.x + 2, rr.y - 1, 20, 20), Over(rr) ? text : muted);
                            if (GUI.Button(rr, new GUIContent("", "Revert file"), GUIStyle.none)) LiveAgent.Say(chat, LiveAgent.RevertFile(l, path));
                        }
                        break;
                    }
                    case B.Steps:
                        Steps(full, b, lines, busyHere && lines.Skip(b.b + 1).All(x => x.queued)); break;
                    case B.Permit:
                        PermitCard(new Rect(full.x, y, cw, b.h), asks[b.a]); break;
                    case B.Busy:
                    {   // like Claude Code's status line: FlexLab's flask pulsing, what it does, for how long, how much it wrote
                        float t = (float)EditorApplication.timeSinceStartup;
                        IconTube(new Rect(full.x - 2, y + 1, 18, 18), new Color(accent.r, accent.g, accent.b, 0.45f + 0.55f * Mathf.Abs(Mathf.Sin(t * 2.2f))));
                        var now = LiveAgent.NowIn(chat) ?? "thinking";
                        bool hookWait = now.StartsWith("waits for Claude Code's");
                        var verb = !string.IsNullOrWhiteSpace(partial) ? "Writing" : hookWait ? "Waiting" : now.StartsWith("think") ? "Thinking" : now.Contains("helper") ? char.ToUpperInvariant(now[0]) + now.Substring(1) : "Working";
                        int tok = LiveAgent.TokensIn(chat);
                        var tail = (hookWait ? now.Substring("waits ".Length) + " · " : "") + LiveAgent.ElapsedIn(chat) + (tok > 0 ? " · ↓ " + (tok >= 1000 ? $"{tok / 1000f:0.#}k" : tok.ToString()) + " tokens" : "");
                        // what Unity is doing meanwhile: why a step takes long ("Unity is compiling scripts — 12 s"), or that it waits for the typing
                        var unity = UnityPhase.Now() ?? (TypingHold.Holding && (AgentCompile.Waiting || AgentPlay.Busy) ? "Unity waits for you to stop typing to reload scripts" : null);
                        if (unity != null) tail += " · " + unity;
                        var vs = Sty(sStep, 13, accent);
                        var vt = verb + "…"; float vw2 = vs.CalcSize(new GUIContent(vt)).x;
                        GUI.Label(new Rect(full.x + 18, y, vw2, 20), vt, vs);
                        GUI.Label(new Rect(full.x + 18 + vw2 + 8, y, cw - vw2 - 26, 20), tail, Sty(sStep, 12, sStep.normal.textColor));
                        break;
                    }
                }
                y += b.h;
            }
            DrawTip(x0 + cw);
            if (Event.current.type == EventType.Repaint) tipTitle = null;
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
        internal static (string body, string q, List<string> opts) Question(string t)
        {
            var m = QBlock.Match(t ?? "");
            if (!m.Success) return Loose(t ?? "");
            var opts = Regex.Matches(m.Groups[2].Value, @"(?m)^\s*\d+[.)]\s*(.+?)\s*$").Cast<Match>().Select(x => x.Groups[1].Value).Where(x => x.Length > 0).ToList();
            return (t.Substring(0, m.Index).TrimEnd(), m.Groups[1].Value.Trim(), opts);
        }
        // the agent asked in plain words instead ("Question: … Options: (a) … (b) …", anywhere in the answer): the lettered options become
        // buttons too, taken out of the text; the question is the "Question:" sentence, or the line before the options
        static readonly Regex LooseOpt = new(@"^\s*(?:[-*•]\s*)?(?:\*\*)?\(?([a-dа-г]|[1-4])\)(?:\*\*)?[.:]?\s+(.+?)\s*$");
        static readonly Regex LooseAsk = new(@"(?i)(вопрос|question|вариант|option|выбери|choose|which one)");
        static (string body, string q, List<string> opts) Loose(string t)
        {
            var lines = t.Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                if (!LooseOpt.IsMatch(lines[i])) continue;
                int end = i, start = i;
                while (start > 0 && LooseOpt.IsMatch(lines[start - 1])) start--;
                int n = end - start + 1;
                if (n < 2 || n > 5) { i = start; continue; }
                var before = string.Join("\n", lines.Take(start));
                if (!LooseAsk.IsMatch(before.Length > 600 ? before.Substring(before.Length - 600) : before)) { i = start; continue; }
                var opts = lines.Skip(start).Take(n).Select(l => LooseOpt.Match(l).Groups[2].Value.Replace("**", "").Replace("`", "").Trim()).ToList();
                var qm = Regex.Match(before, @"(?i)(?:\*\*)?(?:вопрос|question)\s*:\s*(.+?)(?:\*\*|[.?!](?:\s|$)|$)");
                string q = qm.Success ? qm.Groups[1].Value.Replace("**", "").Trim()
                    : lines.Take(start).LastOrDefault(l => l.Trim().Length > 0)?.Replace("**", "").Trim().TrimEnd(':');
                if (string.IsNullOrEmpty(q)) q = "Which one?";
                if (q.Length > 160) q = q.Substring(0, 157) + "…";
                var body = string.Join("\n", lines.Take(start).Concat(lines.Skip(end + 1))).Trim();
                return (body, q, opts);
            }
            return (t, null, null);
        }
        // like Claude Code's: every option in full (wrapped, not cut), and a last row to type your own answer
        GUIStyle OptStyle => new GUIStyle(sChip) { fontSize = 12, wordWrap = true, alignment = TextAnchor.MiddleLeft };
        float OptH(string o, float w) => Mathf.Max(28, OptStyle.CalcHeight(new GUIContent(o), w - 16 - 38) + 10);
        const float OtherH = 32;
        float CardH(string q, List<string> opts, float w) => 14 + new GUIStyle(sText) { fontStyle = FontStyle.Bold }.CalcHeight(new GUIContent(q), w - 24) + 8
            + opts.Sum(o => OptH(o, w) + 4) + OtherH + 4 + 8;
        readonly Dictionary<string, string> otherAnswer = new();   // what the person types in a card's last row, per chat
        /// The answer goes to the card's own chat (not whichever chat was opened last) and the agent goes on from it.
        void Card(Rect r, string q, List<string> opts, bool live, LiveAgent.Chat chat)
        {
            Box(r, field, 12); Frame(r, live ? new Color(accent.r, accent.g, accent.b, 0.6f) : line, 12);
            var qs = new GUIStyle(sText) { fontStyle = FontStyle.Bold };
            float qh = qs.CalcHeight(new GUIContent(q), r.width - 24);
            GUI.Label(new Rect(r.x + 12, r.y + 10, r.width - 24, qh), q, qs);
            float y = r.y + 10 + qh + 8;
            for (int i = 0; i < opts.Count; i++)
            {
                var o = opts[i]; float oh = OptH(o, r.width); var b = new Rect(r.x + 8, y, r.width - 16, oh);
                bool hov = live && Over(b), rec = o.ToLowerInvariant().Contains("(recommended)");
                Box(b, hov ? sel : rec && live ? new Color(accent.r, accent.g, accent.b, 0.14f) : hover, 8);
                var os = new GUIStyle(OptStyle) { normal = { textColor = live ? (hov ? text : rec ? accent : text) : faint } };
                GUI.Label(new Rect(b.x + 10, b.y, 22, Mathf.Min(28, b.height)), (i + 1) + ".", new GUIStyle(os) { wordWrap = false });
                GUI.Label(new Rect(b.x + 30, b.y, b.width - 38, b.height), o, os);
                if (live && GUI.Button(b, GUIContent.none, GUIStyle.none)) { LiveAgent.Ask(chat, o.Replace("(recommended)", "").Trim()); stick = true; GUIUtility.ExitGUI(); }
                y += oh + 4;
            }
            // the last row: your own answer (Enter sends it to this card's chat)
            var fr = new Rect(r.x + 8, y, r.width - 16, OtherH - 4);
            Box(fr, hover, 8);
            var fs = new GUIStyle(sChip) { fontSize = 12, normal = { textColor = live ? text : faint } };
            GUI.Label(new Rect(fr.x + 10, fr.y, 22, fr.height), (opts.Count + 1) + ".", fs);
            var ctl = "FlexLabCardOther:" + chat?.id;
            otherAnswer.TryGetValue(ctl, out var typed); typed ??= "";
            var tr = new Rect(fr.x + 30, fr.y + 3, fr.width - 38, fr.height - 6);
            if (!live) { GUI.Label(tr, "Something else", new GUIStyle(fs) { normal = { textColor = faint } }); return; }
            var e = Event.current;
            bool focused = GUI.GetNameOfFocusedControl() == ctl;
            if (focused && e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) && !e.shift && typed.Trim().Length > 0)
            {
                otherAnswer.Remove(ctl); GUI.FocusControl(null); e.Use();
                LiveAgent.Ask(chat, typed.Trim()); stick = true; GUIUtility.ExitGUI();
            }
            GUI.SetNextControlName(ctl);
            var ts = new GUIStyle(fs) { normal = { background = null, textColor = text }, focused = { background = null, textColor = text }, hover = { background = null, textColor = text } };
            typed = GUI.TextField(tr, typed, ts);
            otherAnswer[ctl] = typed;
            if (typed.Length == 0 && !focused) GUI.Label(tr, "Something else…", new GUIStyle(fs) { normal = { textColor = faint } });
        }

        // ── "needs your input": a chat whose agent ended with a question card, or a permission card waits. Until the chat is
        // answered or opened (shown in a window while Unity is in front): an accent dot on it in the list, "FlexLab AI •" on
        // the window tabs, and once, if Unity isn't in front, a system notification (macOS) or a taskbar flash (Windows). ──
        static readonly Dictionary<string, (int n, long t, string key)> waitCache = new();
        /// What this chat waits for from the person ("q:…" a question card, "p:…" a permission card), or null.
        internal static string Waits(LiveAgent.Chat c)
        {
            if (c == null) return null;
            var perm = AgentPermission.For(c.id);
            if (perm.Count > 0) return "p:" + perm[0].id;
            if (c.lines.Count == 0 || LiveAgent.BusyIn(c)) return null;
            var last = c.lines[c.lines.Count - 1];
            if (waitCache.TryGetValue(c.id, out var k) && k.n == c.lines.Count && k.t == last.ticks) return k.key;
            var l = c.lines.LastOrDefault(x => x.kind is LiveAgent.Kind.Me or LiveAgent.Kind.Ai);
            var key = l != null && l.kind == LiveAgent.Kind.Ai && Question(l.text).q != null ? "q:" + c.id + ":" + l.ticks : null;
            waitCache[c.id] = (c.lines.Count, last.ticks, key);
            return key;
        }
        static HashSet<string> seenSet, notifiedSet;
        static HashSet<string> Keys(ref HashSet<string> set, string name) => set ??= new HashSet<string>(SessionState.GetString(name, "").Split('\n').Where(x => x.Length > 0));
        static HashSet<string> Seen => Keys(ref seenSet, "FlexLab.Live.AgentSeen");
        static HashSet<string> Notified => Keys(ref notifiedSet, "FlexLab.Live.AgentNotified");
        static void SaveKeys() { SessionState.SetString("FlexLab.Live.AgentSeen", string.Join("\n", Seen.TakeLast(200))); SessionState.SetString("FlexLab.Live.AgentNotified", string.Join("\n", Notified.TakeLast(200))); }
        /// The chat waits for the person and they haven't opened it since.
        internal static bool NeedsYou(LiveAgent.Chat c) { var k = Waits(c); return k != null && !Seen.Contains(k); }
        internal static void MarkSeen(LiveAgent.Chat c) { var k = Waits(c); if (k != null && Seen.Add(k)) { SaveKeys(); anyWaits = AnyWaits(); } }
        static bool anyWaits, wasActive = true; static double nextWaitLook;
        static bool AnyWaits() => LiveAgent.ChatsFor(null).Any(NeedsYou);

        [InitializeOnLoadMethod] static void WatchWaits() { if (!Application.isBatchMode) EditorApplication.update += WaitTick; }
        static void WaitTick()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now < nextWaitLook) return;
            nextWaitLook = now + 1;
            bool active = UnityEditorInternal.InternalEditorUtility.isApplicationActive || ChatPage.InFront;   // at Unity, or at FlexLab AI's own window
            // questions already there when the editor started aren't news: no notice for them (permission cards are)
            bool primed = SessionState.GetBool("FlexLab.Live.AgentWaitsPrimed", false), changed = false;
            foreach (var c in LiveAgent.ChatsFor(null))
            {
                var k = Waits(c); if (k == null || Seen.Contains(k)) continue;
                if (!primed && k.StartsWith("q:")) { Seen.Add(k); changed = true; continue; }
                if (Notified.Add(k)) { changed = true; if (!active) Notify(c, k); }
            }
            if (!primed) SessionState.SetBool("FlexLab.Live.AgentWaitsPrimed", true);
            if (changed) SaveKeys();
            anyWaits = AnyWaits();
            var title = anyWaits ? " FlexLab AI •" : " FlexLab AI";
            foreach (var w in Resources.FindObjectsOfTypeAll<LiveAgentWindow>())
            {
                if (!w) continue;
                if (w.titleContent.text != title) { w.titleContent = new GUIContent(title, TubeTab); w.Repaint(); }
                else if (active && !wasActive) w.Repaint();   // back in Unity: a chat shown in a window counts as opened
            }
            wasActive = active;
        }

        internal static bool AsksQuestion(string text) => Question(text).q != null;
        /// A notice outside Unity that doesn't take the focus: macOS — a notification; Windows — the taskbar button flashes.
        static void Notify(LiveAgent.Chat c, string key)
        {
            var l = c.lines.LastOrDefault(x => x.kind == LiveAgent.Kind.Ai);
            NotifyText(c, key.StartsWith("p:") ? "asks for permission: " + AgentPermission.For(c.id).FirstOrDefault()?.title : "asks: " + Question(l?.text).q);
        }
        internal static void NotifyText(LiveAgent.Chat c, string what)
        {
            if (Application.isBatchMode) return;   // a background Unity (tests, CI) notifies nobody
            if (what != null && what.Length > 160) what = what.Substring(0, 158) + "…";
            try
            {
                if (Application.platform == RuntimePlatform.OSXEditor)
                {
                    static string Q(string s) => "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ") + "\"";
                    var script = $"display notification {Q(what)} with title \"FlexLab AI\" subtitle {Q(c.Title)} sound name \"Glass\"";
                    Process.Start(new ProcessStartInfo("/usr/bin/osascript", "-e " + Q(script)) { UseShellExecute = false, CreateNoWindow = true });
                }
                else if (Application.platform == RuntimePlatform.WindowsEditor) FlashTaskbar();
            }
            catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI: couldn't show a notice: " + e.Message); }
        }
#if UNITY_EDITOR_WIN
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct FlashInfo { public uint size; public IntPtr hwnd; public uint flags, count, timeout; }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool FlashWindowEx(ref FlashInfo info);
        static void FlashTaskbar()
        {   // the taskbar button flashes until Unity comes to the front (FLASHW_TRAY | FLASHW_TIMERNOFG)
            var h = Process.GetCurrentProcess().MainWindowHandle; if (h == IntPtr.Zero) return;
            var info = new FlashInfo { size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FlashInfo>(), hwnd = h, flags = 2 | 12, count = 5, timeout = 0 };
            FlashWindowEx(ref info);
        }
#else
        static void FlashTaskbar() { }
#endif

        // ── a permission card (full access off): what the agent wants to do, and Allow / Allow for this chat / Deny ──
        float PermitH(AgentPermission.Ask a, float w) => 10 + 20 + 6 + Mono.CalcHeight(new GUIContent(a.summary), w - 40) + 16 + 6 + 18 + 8 + 28 + 10;
        void PermitCard(Rect r, AgentPermission.Ask a)
        {
            Box(r, field, 12); Frame(r, new Color(accent.r, accent.g, accent.b, 0.6f), 12);
            float y = r.y + 10;
            GUI.Label(new Rect(r.x + 12, y, r.width - 24, 20), "FlexLab AI asks: " + a.title, new GUIStyle(sText) { fontStyle = FontStyle.Bold });
            y += 26;
            float sh = Mono.CalcHeight(new GUIContent(a.summary), r.width - 40);
            Box(new Rect(r.x + 12, y, r.width - 24, sh + 16), hover, 8);
            EditorGUI.SelectableLabel(new Rect(r.x + 20, y + 8, r.width - 40, sh), a.summary, Mono);
            y += sh + 16 + 6;
            var left = Mathf.Max(0, (int)(AgentPermission.TimeoutSeconds - ((DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds - a.created)));
            bool plan = a.tool == "ExitPlanMode";   // the plan: start it, or write what to change
            GUI.Label(new Rect(r.x + 12, y, r.width - 24, 18), Fit(plan ? $"Or write what to change · {left / 60}:{left % 60:00}"
                : $"{a.tool} · {a.patternText} · denies in {left / 60}:{left % 60:00}", sStep, r.width - 24), sStep);
            y += 18 + 8;
            var labels = plan ? new[] { "Start", "Change the plan" } : new[] { "Allow", "Allow for this chat", "Deny" };
            var choices = plan ? new[] { AgentPermission.Choice.Allow, AgentPermission.Choice.Deny } : new[] { AgentPermission.Choice.Allow, AgentPermission.Choice.AllowChat, AgentPermission.Choice.Deny };
            float bx = r.x + 8;
            for (int i = 0; i < labels.Length; i++)
            {
                var os = new GUIStyle(sChip) { fontSize = 12, alignment = TextAnchor.MiddleCenter };
                var b = new Rect(bx, y, os.CalcSize(new GUIContent(labels[i])).x + 28, 28);
                bool hov = Over(b);
                Box(b, hov ? sel : i == 0 ? new Color(accent.r, accent.g, accent.b, 0.14f) : hover, 8);
                os.normal.textColor = i == 0 && !hov ? accent : text;
                GUI.Label(b, labels[i], os);
                if (GUI.Button(b, new GUIContent("", i == 1 && !plan ? a.patternText : ""), GUIStyle.none)) { AgentPermission.Answer(a.id, choices[i]); GUIUtility.ExitGUI(); }
                bx = b.xMax + 8;
            }
        }

        /// A message bubble: width, text height, height of the attachments row.
        // a long message of the person's (or a "Fix this" with its stack) shows its first lines until clicked
        Vector2? meDown;
        float MeFoldH() => ChatText.Height("a", 400, true) * 6;
        float MeShown(string chatId, int i, float th)
        {
            float cap = MeFoldH();
            if (th <= cap * 1.3f) return th;   // only a bit longer: no point folding
            return expanded.Contains(chatId + ":me:" + i) ? th + 16 : cap;
        }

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
            float bw = Mathf.Min(Mathf.Max(l.text.Length > 0 ? ChatText.Width(l.text) + 26 : 0, files.Count > 0 ? fw : 0), cw * 0.86f);
            float th = l.text.Length > 0 ? ChatText.Height(l.text, bw - 24, true) : 0;
            float fh = files.Count > 0 ? 54 + (th > 0 ? 4 : -6) : 0;
            return (bw, th, fh);
        }

        // ── the agent's steps, like Claude Code: a summary line; open, a row per step in a rounded box; a row opens to its detail ──
        const float StepRow = 26, ThumbH = 90;
        static bool IsStep(LiveAgent.Line l) => l.kind == LiveAgent.Kind.Step || l.kind == LiveAgent.Kind.Check;   // Check: a saved chat's check card
        static GUIStyle sMono;
        static GUIStyle Mono => sMono ??= new GUIStyle(sStep)
        {
            font = MonoFont(11), fontSize = 11, wordWrap = true,
            alignment = TextAnchor.UpperLeft, richText = false, padding = new RectOffset(0, 0, 0, 0), normal = { textColor = text },
        };

        /// What kind of step a line is, for the summary: read, edit, command, search, check, helper, other — or null (a note, a wait).
        internal static string StepKind(LiveAgent.Line l)
        {
            if (l.kind == LiveAgent.Kind.Check) return "check";
            var t = l.text ?? "";
            switch (string.IsNullOrEmpty(l.tool) ? null : l.tool)   // a saved chat loads a missing string as ""
            {
                case null: break;
                case "Read": case "NotebookRead": case "WebFetch": return "read";
                case "Edit": case "MultiEdit": case "Write": case "NotebookEdit": return "edit";
                case "Bash": return t.Contains("checks in the game") ? "check" : "command";
                case "Grep": case "Glob": case "LS": case "WebSearch": return "search";
                case "mcp__flexlab__run": return t.StartsWith("checks") ? "check" : t.StartsWith("changes") ? "change" : "look";
                case "Task": case "Agent": return "helper";
                default: return "other";
            }
            // a saved step without its tool: from its words
            if (Regex.IsMatch(t, @"^(reads|looks at) ")) return "read";
            if (Regex.IsMatch(t, @"^(edits|writes) ")) return "edit";
            if (Regex.IsMatch(t, @"^(searches|finds files|looks through|looks in the folder)")) return "search";
            if (t.Contains("checks in the game")) return "check";
            if (t.StartsWith("gives a part to a helper")) return "helper";
            if (t.StartsWith("runs")) return "command";
            return null;
        }

        static string StepSummary(List<LiveAgent.Line> lines, int a, int b)
        {
            var kinds = new Dictionary<string, List<string>>();
            for (int i = a; i <= b; i++) { var k = StepKind(lines[i]); if (k == null) continue; if (!kinds.TryGetValue(k, out var l)) kinds[k] = l = new List<string>(); l.Add(lines[i].text); }
            int N(string k, bool distinct = false) => kinds.TryGetValue(k, out var l) ? (distinct ? l.Distinct().Count() : l.Count) : 0;
            string Pl(int n, string one) => n == 1 ? one : one + "s";
            var parts = new List<string>();
            int n;
            if ((n = N("read", true)) > 0) parts.Add($"read {n} {Pl(n, "file")}");
            if ((n = N("edit", true)) > 0) parts.Add($"edited {n} {Pl(n, "file")}");
            if ((n = N("command")) > 0) parts.Add($"ran {n} {Pl(n, "command")}");
            if ((n = N("search")) > 0) parts.Add(n == 1 ? "searched once" : $"searched {n} times");
            if ((n = N("change")) > 0) parts.Add(n == 1 ? "changed the scene" : $"changed the scene {n} times");
            if ((n = N("look")) > 0) parts.Add(n == 1 ? "looked at the game" : $"looked at the game {n} times");
            if ((n = N("check")) > 0) parts.Add(n == 1 ? "checked in the game" : $"checked in the game {n} times");
            if ((n = N("helper")) > 0) parts.Add($"used {n} {Pl(n, "helper")}");
            if ((n = N("other")) > 0) parts.Add($"used {n} {Pl(n, "tool")}");
            var all = b - a + 1;
            var sum = parts.Count > 0 ? string.Join(", ", parts) : $"{all} {Pl(all, "step")}";
            return char.ToUpperInvariant(sum[0]) + sum.Substring(1);
        }

        /// What a run call does, in the step's words: only one with Hot.Expect lines (or a recheck, or tests) is a check;
        /// reading the game is a look, changing the scene or assets is a change, starting Play is just that.
        internal static string RunTitle(JToken input)
        {
            var code = ((string)input?["code"] ?? "") + ((string)input?["file"] ?? "");
            if ((bool?)input?["recheck"] == true) return "checks in the game again";
            if (input?["tests"] != null) return "checks in the game: the project's tests";
            if (code.Length == 0 && input?["patch"] != null) return "checks in the game";
            var play = input?["play"]?.ToString();
            if (code.Length == 0) return play == "restart" ? "restarts Play" : play == "off" ? "stops Play" : play is "on" or "True" ? "starts Play" : "looks at how the last code change went";
            if (code.Contains("Expect(") || code.Contains("Require(")) return "checks in the game";
            if (Regex.IsMatch(code, @"Undo\.|SetActive\(|AddComponent|DestroyImmediate|Instantiate|SaveScene|SaveAssets|CreateAsset|SetDirty|PrefabUtility|\.(position|localPosition|rotation|localScale|sharedMaterial|text|enabled)\s*=[^=]"))
                return "changes the scene";
            return Regex.IsMatch(code, @"yield\s+return") ? "plays the game to look" : "looks at the game";
        }

        /// A row's words and whether it failed (a saved check card: its first line, ✓ or ✗).
        internal static (string text, bool failed) StepRowText(LiveAgent.Line l)
        {
            if (l.kind != LiveAgent.Kind.Check) return (l.text, l.failed);
            var head = (l.text ?? "").Split('\n')[0];
            bool bad = head.StartsWith("✗");
            return ("checks in the game: " + head.TrimStart('✓', '✗', ' '), bad);
        }

        /// What an opened row shows: what the step was given and what came back, each cut to about 30 lines.
        internal static (string detail, string result) StepBody(LiveAgent.Line l)
        {
            string Cut(string t)
            {
                if (string.IsNullOrEmpty(t)) return null;
                var ls = t.Replace("\t", "    ").Split('\n').Select(x => x.Length > 400 ? x.Substring(0, 400) + "…" : x).ToList();
                return ls.Count <= 30 ? string.Join("\n", ls) : string.Join("\n", ls.Take(30)) + $"\n… {ls.Count - 30} more lines";
            }
            if (l.kind == LiveAgent.Kind.Check) { var rest = (l.text ?? "").Split('\n').Skip(1); return (null, Cut(string.Join("\n", rest).Trim())); }
            return (Cut(l.detail), Cut(l.result));
        }
        static bool Openable(LiveAgent.Line l) { var (d, r) = StepBody(l); return d != null || r != null; }

        readonly Dictionary<(LiveAgent.Line, float), float> bodyHeights = new();
        float BodyH(LiveAgent.Line l, float w)
        {
            if (bodyHeights.Count > 2000) bodyHeights.Clear();
            var k = (l, w);
            if (bodyHeights.TryGetValue(k, out var h)) return h;
            var (d, r) = StepBody(l);
            if (DiffOf(l) is { } diff)
            {   // the file, its lines (at most DiffMax and a "more" line), and why it failed
                h = 16 + DiffLH + 2 + Mathf.Min(diff.Count, DiffMax + 1) * DiffLH;
                if (l.failed && r != null) h += Mono.CalcHeight(new GUIContent(r), w - 20) + 6;
                return bodyHeights[k] = h;
            }
            h = 16;
            if (d != null) h += Mono.CalcHeight(new GUIContent(d), w - 20);
            if (d != null && r != null) h += 13;
            if (r != null) h += Mono.CalcHeight(new GUIContent(r), w - 20);
            return bodyHeights[k] = h;   // not kept while a step waits for its result
        }

        /// The first row a run of steps shows: all of them when there are few or it was opened, else the last six.
        static int StepsFrom(int a, int b, bool open, bool done) => open ? a : done ? b + 1 : b - a + 1 <= 8 ? a : b - 5;
        /// The one line above a run of steps: when some are folded, or an open run that can fold again.
        static bool StepsHead(int a, int b, int from, bool open, bool done) => from > a || open && (done || b - a + 1 > 8);

        float StepsH(string chatId, List<LiveAgent.Line> lines, int a, int from, int to, bool open, bool done, float w)
        {
            float h = StepsHead(a, to, from, open, done) ? StepRow : 0;
            if (from > a) h += ShotsH(HiddenShots(lines, a, from));   // folded steps' pictures stay in sight
            for (int i = from; i <= to; i++)
            {
                h += StepRow + ShotsH(lines[i]);
                if (expanded.Contains(chatId + ":s:" + i) && Openable(lines[i])) { var bh = BodyH(lines[i], w - 18); h += bh + 6; if (string.IsNullOrEmpty(lines[i].result)) bodyHeights.Remove((lines[i], w - 18)); }
            }
            return h;
        }

        /// A step in Claude Code's words: "Read Player.cs", "Edited Player.cs", "Ran …" — the one at work keeps its present tense.
        internal static string Past(string t, bool running)
        {
            if (string.IsNullOrEmpty(t)) return "";
            if (running) return char.ToUpperInvariant(t[0]) + t.Substring(1);
            var m = Regex.Match(t, @"^(\w+)(.*)$", RegexOptions.Singleline);
            if (!m.Success) return t;
            var v = m.Groups[1].Value;
            var past = v switch
            {
                "reads" => "Read", "edits" => "Edited", "writes" => "Wrote", "runs" => "Ran", "searches" => "Searched", "finds" => "Found",
                "looks" => "Looked", "checks" => "Checked", "gives" => "Gave", "uses" => "Used", "loads" => "Loaded", "asks" => "Asked",
                "updates" => "Updated", "waits" => "Waited", "stops" => "Stopped", "deletes" => "Deleted", "moves" => "Moved", "copies" => "Copied",
                "makes" => "Made", "marks" => "Marked", "prints" => "Printed", "processes" => "Processed", "opens" => "Opened", "takes" => "Took",
                "restarts" => "Restarted", "undoes" => "Undid", "plays" => "Played", "changes" => "Changed", "starts" => "Started", "saves" => "Saved", "thinks" => "Thought",
                _ => char.ToUpperInvariant(v[0]) + v.Substring(1),
            };
            return past + m.Groups[2].Value;
        }

        /// An edit as diff lines ('-' gone, '+' new, ' ' kept): lines the old and new text share at their start and end are kept lines.
        static readonly Dictionary<LiveAgent.Line, List<(char k, string t)>> diffs = new();
        internal static List<(char k, string t)> DiffOf(LiveAgent.Line l)
        {
            bool edit = l.tool is "Edit" or "MultiEdit", write = l.tool == "Write";
            if (!(edit || write) || string.IsNullOrEmpty(l.detail)) return null;
            if (diffs.TryGetValue(l, out var got)) return got;
            if (diffs.Count > 2000) diffs.Clear();
            var src = l.detail.Replace("\t", "    ").Split('\n').Skip(1).ToList();
            var outp = new List<(char, string)>();
            if (write) outp.AddRange(src.Select(x => ('+', x)));
            else
            {
                var hunk = new List<string>();
                void Flush()
                {
                    var olds = hunk.Where(x => x.StartsWith("- ") || x == "-").Select(x => x.Length > 2 ? x.Substring(2) : "").ToList();
                    var news = hunk.Where(x => x.StartsWith("+ ") || x == "+").Select(x => x.Length > 2 ? x.Substring(2) : "").ToList();
                    int p = 0; while (p < olds.Count && p < news.Count && olds[p] == news[p]) p++;
                    int q = 0; while (q < olds.Count - p && q < news.Count - p && olds[olds.Count - 1 - q] == news[news.Count - 1 - q]) q++;
                    if (outp.Count > 0) outp.Add(('…', ""));
                    for (int i = Mathf.Max(0, p - 2); i < p; i++) outp.Add((' ', olds[i]));   // two lines of context are plenty
                    for (int i = p; i < olds.Count - q; i++) outp.Add(('-', olds[i]));
                    for (int i = p; i < news.Count - q; i++) outp.Add(('+', news[i]));
                    for (int i = news.Count - q; i < Mathf.Min(news.Count, news.Count - q + 2); i++) outp.Add((' ', news[i]));
                    hunk.Clear();
                }
                foreach (var x in src) { if (x == "…") Flush(); else hunk.Add(x); }
                Flush();
            }
            return diffs[l] = outp;
        }
        static GUIStyle sMonoLine;
        static GUIStyle MonoLine => sMonoLine ??= new GUIStyle(Mono) { wordWrap = false, clipping = TextClipping.Clip };
        // a variant of a style, made once and kept: the chat repaints many times a second, a new GUIStyle for every row each time is garbage.
        // Never change the one returned (it is shared).
        static readonly Dictionary<(GUIStyle, int, Color, TextAnchor, FontStyle), GUIStyle> variants = new();
        static GUIStyle Sty(GUIStyle b, int size, Color color, TextAnchor? align = null)
        {
            var key = (b, size, color, align ?? b.alignment, b.fontStyle);
            if (!variants.TryGetValue(key, out var st)) { if (variants.Count > 500) variants.Clear(); variants[key] = st = new GUIStyle(b) { fontSize = size, alignment = key.Item4, normal = { textColor = color } }; }
            return st;
        }
        static float DiffLH => Mathf.Ceil(Mono.lineHeight) + 5;
        const int DiffMax = 40;

        void Steps(Rect r, Block b, List<LiveAgent.Line> lines, bool live)
        {
            var e = Event.current; var chatId = Chat.id;
            int from = StepsFrom(b.a, b.b, b.open, b.done);
            float y = r.y;
            if (StepsHead(b.a, b.b, from, b.open, b.done))
            {   // a long run: one line for its earlier steps (what they were), click to show them all
                var head = new Rect(r.x, y, r.width, StepRow);
                bool hov = Over(head);
                var st = new GUIStyle(sStep) { fontSize = 12, normal = { textColor = hov ? text : muted } };
                var sum = b.open ? "Show fewer steps" : (from > b.b ? (from - b.a == 1 ? "1 step · " : $"{from - b.a} steps · ") : $"{from - b.a} earlier steps · ") + char.ToLowerInvariant(StepSummary(lines, b.a, from - 1)[0]) + StepSummary(lines, b.a, from - 1).Substring(1);
                float sw = Mathf.Min(st.CalcSize(new GUIContent(sum)).x, head.width - 30);
                GUI.Label(new Rect(head.x + 18, head.y, sw, head.height), Fit(sum, st, sw), st);
                float hx = head.x + 18 + sw;
                int nf = 0; for (int i = b.a; i < from; i++) if (StepRowText(lines[i]).failed) nf++;
                if (nf > 0 && !b.open)
                {   // a failure among the hidden steps still shows
                    var fs = new GUIStyle(st) { normal = { textColor = errText } }; var ft = $" · {nf} failed";
                    float fw = fs.CalcSize(new GUIContent(ft)).x; GUI.Label(new Rect(hx, head.y, fw, head.height), ft, fs); hx += fw;
                }
                if (!b.open)
                {   // what the hidden edits added and removed, like Claude Code's "+74 −3"
                    int pl = 0, mi = 0;
                    for (int i = b.a; i < from; i++) if (DiffOf(lines[i]) is { } d) { pl += d.Count(x => x.k == '+'); mi += d.Count(x => x.k == '-'); }
                    var ps = new GUIStyle(MonoLine) { fontSize = 11, alignment = TextAnchor.MiddleLeft, normal = { textColor = green } };
                    if (pl > 0) { var pt = " +" + pl; float pw = ps.CalcSize(new GUIContent(pt)).x; GUI.Label(new Rect(hx, head.y, pw, head.height), pt, ps); hx += pw; }
                    if (mi > 0) { ps.normal.textColor = bad; var mt = " −" + mi; float mw = ps.CalcSize(new GUIContent(mt)).x; GUI.Label(new Rect(hx, head.y, mw, head.height), mt, ps); hx += mw; }
                    hx += 4;
                }
                IconChevron(new Rect(hx, head.y + 5, 16, 16), hov ? text : muted, b.open);
                EditorGUIUtility.AddCursorRect(head, MouseCursor.Link);
                if (e.type == EventType.MouseDown && e.button == 0 && hov) { if (!expanded.Remove(b.key)) expanded.Add(b.key); e.Use(); Repaint(); }
                if (!b.open) { y += StepRow; y += Shots(new Rect(r.x + 18, y, r.width - 18, 0), HiddenShots(lines, b.a, from)); }
            }
            if (StepsHead(b.a, b.b, from, b.open, b.done) && b.open) y += StepRow;
            float t = (float)EditorApplication.timeSinceStartup;
            for (int i = from; i <= b.b; i++)
            {
                var l = lines[i]; var (rt, failed) = StepRowText(l);
                bool running = live && i == b.b && string.IsNullOrEmpty(l.result) && l.kind != LiveAgent.Kind.Check;
                bool can = Openable(l), open = can && expanded.Contains(chatId + ":s:" + i);
                var row = new Rect(r.x, y, r.width, StepRow);
                bool rh = can && Over(row);
                // the mark: green done, red failed, a pulsing accent dot while it works, grey for a note
                var dot = Center(new Rect(row.x, row.y, 12, StepRow), 7, 7);
                var dc = failed ? bad : running ? new Color(accent.r, accent.g, accent.b, 0.4f + 0.6f * Mathf.Abs(Mathf.Sin(t * 3))) : StepKind(l) != null ? green : faint;
                Box(dot, dc, 3.5f);
                var ls = Sty(sStep, 13, rh || running ? text : muted);
                var label = Past(rt, running) + (running ? "…" : "");
                float x = row.x + 18, room = row.width - 18 - 22;
                var diff = DiffOf(l);
                string extra = null; int plus = 0, minus = 0;
                if (diff != null) { plus = diff.Count(d => d.k == '+'); minus = diff.Count(d => d.k == '-'); }
                else if (l.tool == "Bash" && !string.IsNullOrEmpty(l.detail) && !(l.text ?? "").StartsWith("checks")) extra = l.detail.TrimStart('$', ' ').Split('\n')[0];
                else if (StepKind(l) is "check" or "look" or "change" && !string.IsNullOrEmpty(l.result)) extra = l.result.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.Length > 0);   // what the check found
                float lw = Mathf.Min(ls.CalcSize(new GUIContent(label)).x, room);
                var fl = Fit(label, ls, lw); GUI.Label(new Rect(x, row.y, lw, StepRow), new GUIContent(fl, fl != label ? label : ""), ls);   // a hint only when the name is cut
                x += lw + 8;
                if (failed)
                {   // a failed step says so beside its name (its row opens to the error)
                    var fs = Sty(sStep, 12, errText);
                    float fw = fs.CalcSize(new GUIContent("failed")).x; GUI.Label(new Rect(x, row.y, fw, StepRow), "failed", fs); x += fw + 6;
                }
                if (diff != null && !failed)
                {
                    var ps = Sty(MonoLine, 11, green, TextAnchor.MiddleLeft);
                    var ms = Sty(MonoLine, 11, bad, TextAnchor.MiddleLeft);
                    if (plus > 0) { var pt = "+" + plus; float pw = ps.CalcSize(new GUIContent(pt)).x; GUI.Label(new Rect(x, row.y, pw, StepRow), pt, ps); x += pw + 5; }
                    if (minus > 0) { var mt = "−" + minus; float mw = ms.CalcSize(new GUIContent(mt)).x; GUI.Label(new Rect(x, row.y, mw, StepRow), mt, ms); x += mw + 5; }
                }
                else if (extra != null && row.xMax - 24 - x > 40)
                {   // the command itself, in code type, as much as fits
                    var cs = Sty(MonoLine, 11, faint, TextAnchor.MiddleLeft);
                    float cw = Mathf.Min(cs.CalcSize(new GUIContent(extra)).x, row.xMax - 24 - x);
                    GUI.Label(new Rect(x, row.y, cw, StepRow), Fit(extra, cs, cw), cs);
                    x += cw + 4;
                }
                if (can && (rh || open)) IconChevron(new Rect(x - 2, row.y + 5, 16, 16), rh ? text : muted, open);
                if (can) EditorGUIUtility.AddCursorRect(row, MouseCursor.Link);
                if (can && e.type == EventType.MouseDown && e.button == 0 && rh) { var k = chatId + ":s:" + i; if (!expanded.Remove(k)) expanded.Add(k); e.Use(); Repaint(); }
                y += StepRow;
                y += Shots(new Rect(r.x + 18, y, r.width - 18, 0), l);   // its screenshots, always in sight (like pictures in Claude)
                if (!open) continue;
                float bh = BodyH(l, r.width - 18);
                var db = new Rect(r.x + 18, y, r.width - 18, bh);
                Box(db, CodeBg, 8); Frame(db, line, 8);
                float dy = db.y + 8;
                var (d, res) = StepBody(l);
                if (diff != null)
                {   // the edit: removed lines red, added green, like a code review
                    float dl = DiffLH;
                    var path = (l.detail ?? "").Split('\n')[0].Replace('\\', '/');
                    var root = Path.GetFullPath(".").Replace('\\', '/') + "/";
                    if (path.StartsWith(root)) path = path.Substring(root.Length);   // Assets/…, not the whole disk path
                    GUI.Label(new Rect(db.x + 10, dy, db.width - 20, dl), Fit(path, MonoLine, db.width - 20), new GUIStyle(MonoLine) { normal = { textColor = muted } });
                    dy += dl + 2;
                    int n = 0;
                    foreach (var (k, txt) in diff)
                    {
                        if (n++ >= DiffMax) { GUI.Label(new Rect(db.x + 10, dy, db.width - 20, dl), $"… {diff.Count - DiffMax} more lines", new GUIStyle(MonoLine) { normal = { textColor = faint } }); dy += dl; break; }
                        var lr = new Rect(db.x + 1, dy, db.width - 2, dl);
                        if (k == '+') Box(lr, new Color(green.r, green.g, green.b, 0.14f), 0);
                        else if (k == '-') Box(lr, new Color(bad.r, bad.g, bad.b, 0.16f), 0);
                        var lsx = new GUIStyle(MonoLine) { normal = { textColor = k == '+' ? (dark ? Hex("#B5E0BC") : Hex("#1E6B2C")) : k == '-' ? (dark ? Hex("#F2B8B0") : Hex("#9E2B1F")) : muted } };
                        GUI.Label(new Rect(lr.x + 9, dy, 14, dl), k == '…' ? "⋯" : k.ToString(), lsx);
                        GUI.Label(new Rect(lr.x + 24, dy, lr.width - 30, dl), txt, lsx);
                        dy += dl;
                    }
                    if (failed && res != null) { var rs = new GUIStyle(Mono) { normal = { textColor = errText } }; float h = rs.CalcHeight(new GUIContent(res), db.width - 20); EditorGUI.SelectableLabel(new Rect(db.x + 10, dy + 6, db.width - 20, h), res, rs); }
                    y += bh + 6;
                    continue;
                }
                if (d != null) { float h = Mono.CalcHeight(new GUIContent(d), db.width - 20); EditorGUI.SelectableLabel(new Rect(db.x + 10, dy, db.width - 20, h), d, Mono); dy += h; }
                if (d != null && res != null) { Box(new Rect(db.x + 8, dy + 6, db.width - 16, 1), line, 0); dy += 13; }
                if (res != null)
                {
                    var rs = new GUIStyle(Mono) { normal = { textColor = failed ? errText : muted } };
                    float h = rs.CalcHeight(new GUIContent(res), db.width - 20); EditorGUI.SelectableLabel(new Rect(db.x + 10, dy, db.width - 20, h), res, rs); dy += h;
                }
                y += bh + 6;
            }
        }
        const float ShotH = 150;
        static readonly LiveAgent.Line hiddenShots = new();
        static LiveAgent.Line HiddenShots(List<LiveAgent.Line> lines, int a, int from)
        {
            hiddenShots.files.Clear();
            for (int i = a; i < from; i++) if (lines[i].files != null) foreach (var f in lines[i].files) if (FlexSystem.IsImage(f) && !hiddenShots.files.Contains(f)) hiddenShots.files.Add(f);
            if (hiddenShots.files.Count > 8) hiddenShots.files.RemoveRange(0, hiddenShots.files.Count - 8);   // the latest first in the row: as many as fit
            hiddenShots.files.Reverse();
            return hiddenShots;
        }
        static float ShotsH(LiveAgent.Line l) => l.files?.Count > 0 ? ShotH + 10 : 0;
        /// A step's pictures (a check's screenshots, a screenshot it took or looked at) in one row under it, as many as fit; click opens one.
        float Shots(Rect r, LiveAgent.Line l)
        {
            float h = ShotsH(l); if (h == 0) return 0;
            float px = r.x;
            foreach (var f in l.files)
            {
                var tex = Thumb(f); if (tex == null) continue;
                float w = Mathf.Clamp(ShotH * tex.width / Mathf.Max(1, tex.height), 60, 300);
                var tile = new Rect(px, r.y + 4, w, ShotH);
                if (tile.xMax > r.xMax && px > r.x) break;
                tile.width = Mathf.Min(tile.width, r.xMax - px);
                if (Paint) { GUI.DrawTexture(tile, tex, ScaleMode.ScaleAndCrop, true, 0, Color.white, 0, 8); Frame(tile, line, 8); }
                Picture(tile, f);
                px += tile.width + 6;
            }
            return h;
        }
        /// A picture in the chat: click — it opens beside the chat (fits the panel, grows with it); drag — the file goes where it's dropped
        /// (Project window, the input, other windows); right click — Copy image, Save image.
        static Vector2 picDown; static string picPressed;
        void Picture(Rect tile, string f)
        {
            var e = Event.current;
            EditorGUIUtility.AddCursorRect(tile, MouseCursor.Link);
            if (Over(tile) && Paint) GUI.Label(tile, new GUIContent("", ""));
            switch (e.type)
            {
                case EventType.MouseDown when e.button == 0 && Over(tile): picDown = e.mousePosition; picPressed = f; e.Use(); break;
                case EventType.MouseDrag when picPressed == f && (e.mousePosition - picDown).sqrMagnitude > 36:
                {
                    picPressed = null;
                    DragAndDrop.PrepareStartDrag();
                    DragAndDrop.paths = new[] { f };
                    var root = Path.GetFullPath(".") + Path.DirectorySeparatorChar;
                    var asset = f.StartsWith(root) ? AssetDatabase.LoadMainAssetAtPath(f.Substring(root.Length).Replace('\\', '/')) : null;
                    DragAndDrop.objectReferences = asset ? new[] { asset } : new UnityEngine.Object[0];
                    DragAndDrop.StartDrag(Path.GetFileName(f)); e.Use(); break;
                }
                case EventType.MouseUp when e.button == 0 && picPressed == f:
                    picPressed = null; if (Over(tile) && !ShowPreview(f, 0)) EditorUtility.OpenWithDefaultApp(f); e.Use(); break;
                case EventType.ContextClick when Over(tile):
                case EventType.MouseDown when e.button == 1 && Over(tile):
                {
                    var m = new FlexMenu();
                    m.AddItem(new GUIContent("Copy image"), false, () => CopyPicture(f));
                    m.AddItem(new GUIContent("Save image"), false, () =>
                    {
                        var to = EditorUtility.SaveFilePanel("Save image", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.GetFileName(f), Path.GetExtension(f).TrimStart('.'));
                        if (!string.IsNullOrEmpty(to)) try { File.Copy(f, to, true); } catch (Exception ex) { FlexLog.LogWarning("[live] couldn't save the image: " + ex.Message); }
                    });
                    m.ShowAsContext(); e.Use(); break;
                }
            }
        }
        /// The picture itself onto the clipboard (paste it into a chat, Telegram, an image editor) — Unity has no call for it, so the OS does it.
        static void CopyPicture(string f)
        {
            try
            {
                var full = Path.GetFullPath(f);
                System.Diagnostics.ProcessStartInfo psi;
                if (Application.platform == RuntimePlatform.OSXEditor)
                {
                    var kind = Path.GetExtension(full).ToLowerInvariant() is ".jpg" or ".jpeg" ? "JPEG picture" : "«class PNGf»";
                    var script = "set the clipboard to (read (POSIX file \"" + full.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\") as " + kind + ")";
                    psi = new System.Diagnostics.ProcessStartInfo("osascript", "-e " + QuoteArg(script));
                }
                else if (Application.platform == RuntimePlatform.WindowsEditor)
                    psi = new System.Diagnostics.ProcessStartInfo("powershell", "-NoProfile -STA -Command \"Add-Type -AssemblyName System.Windows.Forms,System.Drawing; " +
                        $"[System.Windows.Forms.Clipboard]::SetImage([System.Drawing.Image]::FromFile('{full.Replace("'", "''")}'))\"");
                else psi = new System.Diagnostics.ProcessStartInfo("sh", $"-c \"xclip -selection clipboard -t image/png -i '{full.Replace("'", "")}'\"");
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception ex) { FlexLog.LogWarning("[live] couldn't copy the picture: " + ex.Message); }
        }
        static string QuoteArg(string a) => "\"" + a.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        static Color CodeBg => EditorGUIUtility.isProSkin ? Hex("#212121") : Hex("#F1EFE8");

        // ── a note above the input (the latest Console error, a big chat): one line; a click on its text opens it to the whole text ──
        string chipOpen;   // the text of the note opened in full (another note starts closed)
        static GUIStyle sChipText, sChipWrap;
        const float ChipBtnW = 74, ChipXW = 22;
        float ChipH(string msg, float w)
        {
            if (chipOpen != msg) return 28;
            sChipWrap ??= new GUIStyle(sSideSub) { fontSize = 11, wordWrap = true, alignment = TextAnchor.UpperLeft, normal = { textColor = text } };
            return Mathf.Min(260, Mathf.Max(28, sChipWrap.CalcHeight(new GUIContent(msg), w - ChipBtnW - ChipXW - 30) + 14));
        }
        /// The note's text: one line, or (opened) all of it; a click on it opens or closes it.
        void ChipText(Rect r, string msg, string prefix)
        {
            sChipText ??= new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleLeft, normal = { textColor = text } };
            sChipWrap ??= new GUIStyle(sSideSub) { fontSize = 11, wordWrap = true, alignment = TextAnchor.UpperLeft, normal = { textColor = text } };
            var tr = new Rect(r.x + 10, r.y, r.width - ChipBtnW - ChipXW - 26, r.height);
            bool open = chipOpen == msg;
            if (open) GUI.Label(new Rect(tr.x, tr.y + 7, tr.width, tr.height - 7), prefix + msg, sChipWrap);
            else GUI.Label(tr, new GUIContent(Fit(prefix + msg.Split('\n')[0].Trim(), sChipText, tr.width - 4), ""), sChipText);
            EditorGUIUtility.AddCursorRect(tr, MouseCursor.Link);
            if (Event.current.type == EventType.MouseDown && Event.current.button == 0 && tr.Contains(Event.current.mousePosition)) { chipOpen = open ? null : msg; Event.current.Use(); Repaint(); }
        }
        Rect ChipBtn(Rect r) => new(r.xMax - ChipBtnW - ChipXW - 10, r.y + 3, ChipBtnW, 22);
        Rect ChipX(Rect r) => new(r.xMax - ChipXW - 4, r.y, ChipXW, 28);

        // the latest Console error: "Fix this" sends it (with its stack) to FlexLab AI; ✕ hides it
        string dismissedErr;
        static string ErrText(string err) => string.Join("\n", err.Split('\n').Take(14)).Trim();
        void ErrorChip(Rect r, string err)
        {
            Box(r, errBg, 10); Frame(r, new Color(errText.r, errText.g, errText.b, 0.45f), 10);
            ChipText(r, ErrText(err), "⚠  ");
            if (Pill(ChipBtn(r), "Fix this", false)) { dismissedErr = err; LiveAgent.FixError(err, LiveAgent.LastErrorStack, Chat); }
            if (GUI.Button(ChipX(r), new GUIContent("✕"), new GUIStyle(sSideSub) { alignment = TextAnchor.MiddleCenter })) dismissedErr = err;
        }

        // a big idle chat: "Compact" asks Claude Code for a summary in place of the old turns; ✕ hides it
        string dismissedCompact;
        static string CompactText(LiveAgent.Chat chat) => $"Big chat: {chat.ctx / 1000}K tokens";
        void CompactChip(Rect r, LiveAgent.Chat chat)
        {
            Box(r, field, 10); Frame(r, line, 10);
            ChipText(r, CompactText(chat), "");
            if (Pill(ChipBtn(r), "Compact", false)) { dismissedCompact = chat.id + chat.doneAt; LiveAgent.Compact(chat); }
            if (GUI.Button(ChipX(r), new GUIContent("✕"), new GUIStyle(sSideSub) { alignment = TextAnchor.MiddleCenter })) dismissedCompact = chat.id + chat.doneAt;
        }

        // ── input ──
        Rect composerBox;
        void Composer(Rect box, float th, float attH, float selH, LiveAgent.Chat chat)
        {
            composerBox = box;
            var e = Event.current;
            bool busyAny = LiveAgent.Busy, busyHere = LiveAgent.BusyIn(chat);
            bool focused = GUI.GetNameOfFocusedControl() == "agentInput";
            inputFocusedNow = focused;
            if (focused && e.type == EventType.KeyDown) TypingHold.Note();   // arrows, a selection, a pause to think: still typing
            NoteTyping();
            // the next step Claude Code guessed (AgentSuggest): only in this chat's empty input after its turn, not while a card waits for an answer
            if (input.Length > 0) AgentSuggest.Drop(chat.id);   // typing (or dictation, a paste) makes it go
            _ = AgentSuggest.Flag;   // finds out early (once per Claude Code version) whether this Claude Code can suggest, so the first request has it
            var sug = input.Length == 0 && attach.Count == 0 && !busyHere ? AgentSuggest.For(chat.id) : null;
            if (sug != null && (AgentPermission.Waiting(chat.id) || chat.lines.LastOrDefault(l => l.kind != LiveAgent.Kind.Done) is { kind: LiveAgent.Kind.Ai } last && Question(last.text).q != null)) sug = null;
            Box(box, field, 14);
            Frame(box, FlexDictation.Active ? new Color(accent.r, accent.g, accent.b, 0.7f) : focused ? Color.Lerp(line, muted, 0.45f) : line, 14);   // like the app: a quiet border, a little lighter in focus

            float top = box.y + 10;
            if (selH > 0) { var hr = new Rect(box.x + 10, top, box.width - 20, 22); if (SkillMatches().Count > 0) SkillHint(hr); else if (Mentions().Count > 0) MentionHint(hr); else SelectionHint(hr); top += selH; }
            if (attH > 0) { Attachments(new Rect(box.x + 10, top, box.width - 20, 56)); top += attH; }
            // one row, like Claude Code: + on the left, the text, then send (only with something to send) and the mic on the right
            float contentH = Mathf.Max(th, 30);
            var textR = new Rect(box.x + InL, top + (contentH - th) / 2, box.width - InL - InR, th);
            float rowY = box.yMax - 10 - 30;   // the icons sit by the last line
            var plus = new Rect(box.x + 8, rowY + 2, 26, 26);
            if (IconButton(plus, IconPlus, "Attach")) AttachMenu(plus);

            var mic = new Rect(box.xMax - 8 - 30, rowY, 30, 30);
            var sb = new Rect(mic.x - 32, rowY, 30, 30);
            bool has = input.Trim().Length > 0 || attach.Count > 0;
            bool can = has;   // other chats work on their own; while it works here, the message reaches it right away
            if (busyHere && !has)
            {
                bool hov = Over(sb);
                Box(sb, hov ? Color.Lerp(text, accent, 0.3f) : text, ButtonRadius + 1);
                Box(Center(sb, 10, 10), field, 2);
                if (GUI.Button(sb, new GUIContent("", "Stop"), GUIStyle.none)) LiveAgent.Stop(chat);
            }
            else if (has)
            {   // ↵ like Claude Code's: plain, no colour, only when there is something to send
                bool hov = Over(sb);
                if (hov) Box(sb, hover, ButtonRadius);
                IconEnter(sb, hov ? Color.white : text);
                if (GUI.Button(sb, new GUIContent("", "Send · Enter"), GUIStyle.none)) Send();
            }
            if (e.type == EventType.ContextClick && mic.Contains(e.mousePosition)) { LanguageMenu(); e.Use(); }   // right-click: the language
            if (FlexDictation.Active)
            {   // on: an orange rounded square with an orange mic, like Claude Code's (blue there); it breathes while starting or transcribing
                float a = FlexDictation.Listening ? 1 : 0.55f + 0.45f * Mathf.Sin((float)EditorApplication.timeSinceStartup * 8);
                Box(mic, new Color(accent.r, accent.g, accent.b, 0.22f * a), 8);
                IconMic(mic, new Color(accent.r, accent.g, accent.b, Mathf.Lerp(0.6f, 1, a)));
                if (GUI.Button(mic, new GUIContent("", "Stop dictation"), GUIStyle.none)) FlexDictation.Stop();
            }
            else if (IconButton(mic, IconMic, $"Dictate · {LanguageName()}"))
            { dictBase = input; dictWindow = this; FlexDictation.Start(); }

            // under the box, on the right: model and effort, the mode, the limits ring; on the left: dictation, context, Play
            var bar = new Rect(box.x, box.yMax + 4, box.width, 26);
            var eff = Array.IndexOf(LiveAgent.Efforts, LiveAgent.Effort); if (eff < 0) eff = 2;
            var acc = Array.IndexOf(LiveAgent.Accesses, LiveAgent.Access);
            string modelT = LiveAgent.ModelTitle(LiveAgent.Model), effT = LiveAgent.EffortTitles[eff], accT = LiveAgent.AccessTitles[acc];
            float bx = bar.xMax - 2, minX = bar.x + 60;
            if (UsageRing(new Rect(bx - 28, bar.y, 28, bar.height))) bx -= 32;
            if (BarChip(ref bx, minX, bar.y, accT, null, out var ar)) AccessMenu(ar);
            if (BarChip(ref bx, minX, bar.y, modelT, effT, out var mr)) ModelMenu(mr);
            float cx = bar.x + 6;
            var mid = new Rect(cx, bar.y, bx - 8 - cx, bar.height);
            if (FlexDictation.Active) { }   // dictating: the orange mic says it all, no words under the box
            else if (FlexDictation.Status.Length > 0)
            {   // a problem with dictation: click hides it
                var msg = FlexDictation.Status;
                var ds = new GUIStyle(sChip) { alignment = TextAnchor.MiddleLeft }; ds.normal.textColor = errText;
                GUI.Label(mid, new GUIContent(Fit(msg, ds, mid.width), msg), ds);
                if (GUI.Button(mid, GUIContent.none, GUIStyle.none)) FlexDictation.ClearStatus();
            }
            else
            {
                // how full this chat is: past ~80% it gets slow and forgetful — a new chat (+) is better
                int max = chat.ctxMax > 0 ? chat.ctxMax : EditorPrefs.GetInt("FlexLab.Live.CtxWindow." + LiveAgent.Model, 0);
                int pct = chat.ctx > 0 && max > 0 ? Mathf.Clamp(Mathf.RoundToInt(100f * chat.ctx / max), 0, 100) : -1;
                var cs = new GUIStyle(sChip) { alignment = TextAnchor.MiddleLeft, normal = { textColor = pct >= 80 ? errText : pct >= 60 ? accent : faint } };
                if (pct >= 0)
                {
                    var ct = new GUIContent("Context " + pct + "%", $"{chat.ctx / 1000}k of {max / 1000}k");
                    float cw2 = cs.CalcSize(ct).x + 4;
                    if (cx + cw2 < bx - 8 && GUI.Button(new Rect(cx, bar.y, cw2, bar.height), ct, cs))
                    {
                        var m = new FlexMenu();
                        m.AddDisabledItem(new GUIContent($"Context {pct}% ({chat.ctx / 1000}k of {max / 1000}k)"));
                        m.AddSeparator("");
                        if (!string.IsNullOrEmpty(chat.session) && !LiveAgent.BusyIn(chat)) m.AddItem(new GUIContent("Compact"), false, () => LiveAgent.Compact(chat));
                        else m.AddDisabledItem(new GUIContent("Compact"));
                        m.AddItem(new GUIContent("New chat"), false, () => LiveAgent.NewChat());
                        m.ShowAsContext();
                    }
                    cx += cw2 + 10;
                }
                if (EditorApplication.isPlaying && cx + 46 < bx - 8)
                {
                    Box(new Rect(cx, bar.y + 9, 6, 6), green, 3);
                    GUI.Label(new Rect(cx + 10, bar.y, 50, bar.height), new GUIContent("Play", "Live edits"), new GUIStyle(sChip) { alignment = TextAnchor.MiddleLeft });
                }
            }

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

            // Tab takes the suggestion into the input (the cursor at its end, to edit or send with Enter); Escape hides it
            if (sug != null && e.type == EventType.KeyDown && (focused || GUIUtility.keyboardControl == 0) && !e.shift && !e.alt && !e.control && !e.command)
            {
                if (e.keyCode == KeyCode.Tab) { input = sug.Value.text; AgentSuggest.Drop(chat.id); releaseInput = true; tabSeen = true; e.Use(); }
                else if (e.keyCode == KeyCode.Escape) { AgentSuggest.Drop(chat.id); e.Use(); }
            }
            if (tabSeen && e.type == EventType.KeyDown && e.keyCode == KeyCode.None && e.character == '\t') { tabSeen = false; e.Use(); }   // its character: no tab in the text

            if (input.Length == 0 && Paint && sug.HasValue)
            {
                var (sugText, _) = sug.Value;
                var tag = "Tab";   // no price beside it: on a subscription it isn't money, and the figure only alarmed
                var ts = new GUIStyle(sChip) { alignment = TextAnchor.UpperRight, normal = { textColor = faint } };
                float tw = ts.CalcSize(new GUIContent(tag)).x + 4;
                GUI.Label(new Rect(textR.x, textR.y, textR.width - tw - 8, textR.height), new GUIContent(Fit(sugText, sHint, textR.width - tw - 8),
                    "Tab: use · Esc: hide"), sHint);
                GUI.Label(new Rect(textR.xMax - tw, textR.y + 1, tw, 18), tag, ts);
            }
            else if (input.Length == 0 && Paint)
                GUI.Label(textR, busyHere ? "Add to the task…" : "Ask or describe a task", sHint);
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
            bool clickIn = e.type == EventType.MouseDown && e.button == 0 && textR.Contains(e.mousePosition);
            // a long text scrolls inside the box like in Claude: the wheel moves it, and it follows what you type or dictate
            // (the end while the text grows at its end, else the cursor)
            string typed;
            // while dictation is on, what it hears is grey and turns white when it stops or the message goes (like the app)
            bool grey = FlexDictation.Active && dictWindow == this && input.Length > dictBase.Length && input.StartsWith(dictBase);
            var ist = grey ? InputClear : sInput;
            // a whole-text selection the person made (Cmd+A, a drag, a double/triple click, Shift-click) stays; Unity's own goes
            bool own = focused && e.type == EventType.KeyDown || e.type == EventType.MouseDrag || e.type == EventType.MouseDown && (e.clickCount > 1 || e.shift)
                || (e.type == EventType.ExecuteCommand || e.type == EventType.ValidateCommand) && e.commandName == "SelectAll";
            float fullH = sInput.CalcHeight(new GUIContent(input + " "), textR.width);
            if (fullH <= textR.height + 1) { LinkMarks(textR, ist); KeepSelection(false); SelectAllOnClick(false); GUI.SetNextControlName("agentInput"); typed = EditorGUI.TextArea(textR, input, ist); KeepSelection(own); if (grey) DictText(textR); inputScroll = Vector2.zero; }
            else
            {
                float iw = textR.width - 12; fullH = sInput.CalcHeight(new GUIContent(input + " "), iw);
                var te = focused ? FieldEditor() : null;
                if (input.Length != inputLenSeen && (te == null || te.cursorIndex >= te.text.Length - 1)) inputScroll.y = fullH;
                else if (te != null && e.type == EventType.KeyDown)
                {   // keep the cursor in sight (arrows, typing in the middle)
                    float cy = te.graphicalCursorPos.y, lh = sInput.lineHeight;
                    if (cy < inputScroll.y) inputScroll.y = cy;
                    else if (cy + lh + 4 > inputScroll.y + textR.height) inputScroll.y = cy + lh + 4 - textR.height;
                }
                inputScroll = GUI.BeginScrollView(textR, inputScroll, new Rect(0, 0, iw, fullH), false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
                LinkMarks(new Rect(0, 0, iw, fullH), ist); KeepSelection(false); SelectAllOnClick(false);
                GUI.SetNextControlName("agentInput");
                typed = EditorGUI.TextArea(new Rect(0, 0, iw, fullH), input, ist);
                KeepSelection(own);
                if (grey) DictText(new Rect(0, 0, iw, fullH));
                GUI.EndScrollView();
            }
            if (typed != input) input = typed;
            inputLenSeen = input.Length;
            if (clickIn) SelectAllOnClick(false);   // Unity selects all the text on the first click into a field — not in a chat
            inputRect = textR;
            if (caretToEnd && GUI.GetNameOfFocusedControl() == "agentInput")
            {   // focusing selects all the text — one key press would wipe it; put the cursor at the end instead
                caretToEnd = false;
                if (FieldEditor() is TextEditor te)
                {
                    te.text = input; te.MoveTextEnd();
                    if (caretTo >= 0) te.cursorIndex = te.selectIndex = Mathf.Min(caretTo, input.Length);   // right after a dropped link
                    caretAt = te.cursorIndex; caretFor = te.text;
                }
                caretTo = -1;
            }
            if (focusInput && e.type == EventType.Repaint) { focusInput = false; EditorGUI.FocusTextInControl("agentInput"); caretToEnd = true; Repaint(); }
            // a click on an empty spot of the box focuses the input
            if (e.type == EventType.MouseDown && box.Contains(e.mousePosition)) { EditorGUI.FocusTextInControl("agentInput"); caretToEnd = true; e.Use(); }
        }

        static GUIStyle inputClear;
        static GUIStyle InputClear
        {
            get
            {
                if (inputClear == null || inputClear.fontSize != sInput.fontSize)
                {
                    inputClear = new GUIStyle(sInput);
                    foreach (var st in new[] { inputClear.normal, inputClear.hover, inputClear.focused, inputClear.active, inputClear.onNormal, inputClear.onFocused })
                        st.textColor = Color.clear;
                }
                return inputClear;
            }
        }
        /// The input's text drawn over the field: what was there before dictation white, what it is hearing now grey.
        void DictText(Rect r)
        {
            if (!Paint) return;
            static string Esc(string t) => t.Replace("<", "<\u200B");   // no rich-text tags from what was said
            string Hex(Color c) => ColorUtility.ToHtmlStringRGB(c);
            var st = new GUIStyle(sInput) { richText = true };
            GUI.Label(r, $"<color=#{Hex(text)}>{Esc(dictBase)}</color><color=#{Hex(muted)}>{Esc(input.Substring(dictBase.Length))}</color>", st);
        }

        /// Cmd/Ctrl+V: things copied in Unity (Cmd+C in Hierarchy, Scene, Project), files copied in Finder/Explorer or
        /// a picture → chips above the text. False — there is only text, paste it as usual.
        bool PasteThings()
        {
            var got = FlexCopy.Pasted();
            if (got.Count > 0) { AddFiles(got); focusInput = true; return true; }
            if (!FlexSystem.ClipboardHasFilesOrImage()) return false;
            // files or a picture: read off Unity's main thread — on Windows a cold PowerShell takes seconds (Unity froze meanwhile);
            // the chips come when it's read
            var dir = LiveAgent.AttachDir;
            System.Threading.Tasks.Task.Run(() => FlexSystem.ClipboardFiles(dir)).ContinueWith(t =>
            {
                var files = t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? t.Result : null;
                EditorApplication.delayCall += () => { if (this != null && files != null && files.Count > 0) { AddFiles(files); focusInput = true; Repaint(); } };
            });
            return true;
        }

        /// What dictation hears goes into the input as you speak (after what was already typed).
        string dictBase = ""; bool releaseInput, caretToEnd, enterSeen, tabSeen; Rect inputRect; int caretTo = -1;
        Vector2 inputScroll; int inputLenSeen;
        const System.Reflection.BindingFlags Internal = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        /// The text editor behind Unity's editor text fields (the one in focus).
        internal static TextEditor FieldEditor() => (typeof(EditorGUI).GetField("s_RecycledEditorInternal", Internal) ?? typeof(EditorGUI).GetField("s_RecycledEditor", Internal))?.GetValue(null) as TextEditor;
        /// Unity selects the whole text whenever the field gets focus (a click, coming back to the window, a drop, after Send):
        /// undo that and keep the cursor where it was; a whole selection the person made themselves stays.
        void KeepSelection(bool own)
        {
            var te = FieldEditor();
            if (te == null || GUI.GetNameOfFocusedControl() != "agentInput" || te.controlID != GUIUtility.keyboardControl) { ownFull = false; return; }
            int n = te.text?.Length ?? 0, lo = Mathf.Min(te.cursorIndex, te.selectIndex), hi = Mathf.Max(te.cursorIndex, te.selectIndex);
            bool full = n > 0 && lo == 0 && hi >= n;
            if (full && !ownFull && !own) { te.cursorIndex = te.selectIndex = caretFor == te.text ? Mathf.Clamp(caretAt, 0, n) : n; full = false; }
            ownFull = full;
            if (!full) { caretAt = te.cursorIndex; caretFor = te.text; }
        }
        static void SelectAllOnClick(bool on) => typeof(EditorGUI).GetField("s_SelectAllOnMouseUp", Internal)?.SetValue(null, on);
        bool sendAfterDictation;   // Send pressed while Groq dictation records: send once its text is in
        bool dropDictation;   // sent during dictation: what it still hears afterwards doesn't come back into the empty input
        static LiveAgentWindow dictWindow;   // the window whose mic is on: what dictation hears goes only into its input
        void OnDictation()
        {
            if (ChatPage.Dictating || dictWindow != null && dictWindow != this) return;   // the page's mic (FlexLab AI Window), or another window's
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
            var m = new FlexMenu();
            foreach (var (code, name) in FlexDictation.Languages) m.AddItem(new GUIContent(name), FlexDictation.Language == code, () => FlexDictation.Language = code);
            m.ShowAsContext();
        }

        /// "5-hour 4% · Week 28%" — a click lists every limit with when it resets (like Claude Desktop) and refreshes them.
        /// Room inside the box left of the text (the +) and right of it (send and the mic)
        const float InL = 42, InR = 76, BarH = 30;

        /// The plan's limit as a ring, like Claude Code's: the 5-hour one, or the week when the plan has no 5-hour limit. A click shows them all.
        bool UsageRing(Rect r)
        {
            var limits = LiveAgent.Limits;
            var l = limits.FirstOrDefault(x => x.name == "5-hour") ?? limits.FirstOrDefault(x => x.name == "Week") ?? limits.FirstOrDefault();
            var tip = menu != null ? "" : string.Join(" · ", limits.Select(x => $"{x.name} {x.used}%"));
            if (Over(r)) Box(r, hover, 7);
            Ring(r, l != null ? l.used / 100f : 0, line, l != null && l.used >= 80 ? errText : accent);
            if (GUI.Button(r, new GUIContent("", tip), GUIStyle.none)) { LiveAgent.RefreshInfo(true); FlexMenu.Card(UsageCard.Size, UsageCard.Draw).DropDown(r, composerBox); }
            return true;
        }

        /// A quiet chip under the box, laid out from the right: "Opus 5.5 High", "Auto"
        bool BarChip(ref float xr, float minX, float y, string main, string sub, out Rect r)
        {
            var ms = new GUIStyle(sChip) { alignment = TextAnchor.MiddleLeft, fontSize = 13 }; var ss = new GUIStyle(ms);
            float mw = ms.CalcSize(new GUIContent(main)).x, sw = sub != null ? ss.CalcSize(new GUIContent(sub)).x + 5 : 0;
            r = new Rect(xr - (mw + sw + 18), y, mw + sw + 18, 26);
            if (r.x < minX) { r = default; return false; }
            xr = r.x - 2;
            bool hov = Over(r);
            if (hov) Box(r, hover, 7);
            ms.normal.textColor = hov ? Color.white : text; ss.normal.textColor = muted;
            GUI.Label(new Rect(r.x + 9, y, mw + 2, 26), main, ms);
            if (sub != null) GUI.Label(new Rect(r.x + 9 + mw + 5, y, sw, 26), sub, ss);
            return GUI.Button(r, GUIContent.none, GUIStyle.none);
        }

        /// ↵ drawn with lines (the font may not have the glyph)
        static void IconEnter(Rect r, Color c)
        {
            if (!Paint) return;
            var o = r.center; Handles.color = c;
            Handles.DrawAAPolyLine(2f, new Vector3(o.x + 6, o.y - 6), new Vector3(o.x + 6, o.y + 2), new Vector3(o.x - 6, o.y + 2));
            Handles.DrawAAPolyLine(2f, new Vector3(o.x - 2.5f, o.y - 1.5f), new Vector3(o.x - 6, o.y + 2), new Vector3(o.x - 2.5f, o.y + 5.5f));
            Handles.color = Color.white;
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
                Box(chip, hov ? sel : hover, ButtonRadius); st.normal.textColor = hov ? text : muted;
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
                    res.Add((c.GetType().Name, $"on {PathOf(go)}", () => Take(LiveAgent.ObjectRef(go, c))));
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
                res.Add((PathOf(g).Split('/').Last(), PathOf(g), () => { mentionObj = g; Repaint(); }));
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
                Box(chip, hov ? sel : hover, ButtonRadius); st.normal.textColor = hov ? text : muted;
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
            Box(chip, hov ? sel_ : hover, ButtonRadius);
            st.normal.textColor = hov ? text : muted; st.alignment = TextAnchor.MiddleCenter;
            GUI.Label(chip, new GUIContent(Fit(label, st, w - 16), "Add selection"), st);
            if (GUI.Button(chip, GUIContent.none, GUIStyle.none)) AddFiles(sel.Select(LiveAgent.ObjectRef));
        }
        static Color sel_ => FlexUI.sel;

        /// Attached things above the text: the shared strip (AttachStrip), also in the FlexLab MCP window.
        readonly AttachStrip strip = new();
        void Attachments(Rect r) => strip.Draw(r, attach, Repaint);
        Dictionary<string, string> Labels() => AttachStrip.Labels(attach);
        void LinkMarks(Rect area, GUIStyle st) => AttachStrip.LinkMarks(input, attach, area, st, "agentInput");
        /// A tile from the strip dropped on the input: its name goes in at the drop point.
        bool DropRef(Event e)
        {
            if (!AttachStrip.DropRef(e, ref input, inputRect, inputScroll, sInput, out var caret)) return false;
            if (caret >= 0) { caretTo = caret; GUIUtility.keyboardControl = 0; focusInput = true; }   // the field shows the new text (a focused one keeps its own copy)
            Repaint(); return true;
        }

        /// Show an attached thing in Unity: a scene object (or a component's object) — selected in Hierarchy and the Scene view;
        /// a project file — in Project; anything else — in Finder / Explorer.
        // under a request, like Claude Code: when, Fork from here, Rewind, Edit, Copy
        // under a message that didn't reach the agent: why (red, the whole reason on hover), Resend, Edit
        void FailedRow(Rect row, LiveAgent.Line l)
        {
            var chat = Chat;
            var st = new GUIStyle(sSideSub) { fontSize = 11 };
            float x = row.xMax - 6;
            Rect Btn(string label) { var w = st.CalcSize(new GUIContent(label)).x + 14; x -= w + 4; return new Rect(x, row.y - 1, w, 20); }
            bool Act(Rect r, string label)
            {
                bool over = Over(r);
                if (over) Box(r, sel, 6);
                GUI.Label(r, label, new GUIStyle(st) { alignment = TextAnchor.MiddleCenter, normal = { textColor = over ? text : muted } });
                EditorGUIUtility.AddCursorRect(r, MouseCursor.Link);
                return GUI.Button(r, GUIContent.none, GUIStyle.none);
            }
            if (Act(Btn("Resend"), "Resend")) Later(() => LiveAgent.Resend(chat, l));
            if (Act(Btn("Edit"), "Edit")) Later(() => { LiveAgent.EditFailed(chat, l); focusInput = true; releaseInput = true; });
            var why = new Rect(row.x, row.y, x - row.x - 8, 18);
            var ws = new GUIStyle(st) { alignment = TextAnchor.MiddleRight, clipping = TextClipping.Clip, normal = { textColor = errText } };
            var say = "⚠ Not sent: " + Regex.Replace(l.sendWhy ?? "", @"^Claude Code returned an error: ", "");
            if (ws.CalcSize(new GUIContent(say)).x > why.width)
            {   // its start stays readable; the whole reason on hover
                int lo = 0, hi = say.Length;
                while (lo < hi) { int mid = (lo + hi + 1) / 2; if (ws.CalcSize(new GUIContent(say.Substring(0, mid) + "…")).x <= why.width) lo = mid; else hi = mid - 1; }
                say = say.Substring(0, lo).TrimEnd() + "…";
            }
            GUI.Label(why, say, ws);
            if (Over(why) && !string.IsNullOrEmpty(l.sendWhy)) { tipAt = why; tipTitle = "Not sent"; tipSub = l.sendWhy; }
        }

        void MeActions(Rect row, int index, LiveAgent.Line l, bool busy)
        {
            var chat = Chat;
            float x = row.xMax - 6;
            bool point = !l.midRun;   // a message written while it worked is part of that request: Copy only
            Rect Btn() { x -= 27; return new Rect(x, row.y - 3, 25, 24); }
            // like Claude Code: a highlight under the icon on hover and a card above it — what it does, or why it can't now
            bool Action(Rect r, System.Action<Rect, Color> icon, string tip, string busyTip, bool on = true)
            {
                bool can = on && !busy; bool over = Over(r);
                // a clear highlight under the icon (the page colour's hover tone barely shows on the chat background)
                if (over) { Box(r, can ? sel : hover, 7); var t = (busy && busyTip != null ? busyTip : tip).Split('\n'); tipAt = r; tipTitle = t[0]; tipSub = t.Length > 1 ? t[1] : null; }
                if (Paint) icon(new Rect(r.x + 1.5f, r.y + 1, 22, 22), over && can ? text : can ? muted : faint);
                EditorGUIUtility.AddCursorRect(r, can ? MouseCursor.Link : MouseCursor.Arrow);
                return GUI.Button(r, GUIContent.none, GUIStyle.none) && can;
            }
            if (Action(Btn(), IconCopy, "Copy", null)) EditorGUIUtility.systemCopyBuffer = l.text ?? "";
            if (point)
            {
                if (Action(Btn(), IconPencil, "Edit", null))
                    Later(() => { var err = LiveAgent.Rewind(chat, index, false); if (err != null) LiveAgent.Say(chat, err); else { focusInput = true; releaseInput = true; } });
                if (Action(Btn(), IconRewind, "Rewind\nUndo this message's changes", null))
                    Later(() =>
                    {
                        var e = LiveAgent.UndoRequest(chat, index);
                        if (e != null) EditorUtility.DisplayDialog("FlexLab AI", e, "OK");
                        else if (LiveAgent.Unsent != null) { focusInput = true; releaseInput = true; }
                    });
                if (Action(Btn(), IconFork, "Fork", null))
                    Later(() => { var err = LiveAgent.ForkAt(chat, index); if (err != null) LiveAgent.Say(chat, err); });
            }
            var when = Ago(l);
            if (when.Length > 0)
            {
                var st = new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleRight };
                GUI.Label(new Rect(row.x, row.y, x - row.x - 6, 18), when, st);
            }
        }

        // under an answer, like Claude: Copy, Fork from here (left)
        void AiActions(Rect row, int index, string body, bool busy)
        {
            var chat = Chat; float x = row.x - 4;
            bool Act(System.Action<Rect, Color> icon, string tip, bool can)
            {
                var r = new Rect(x, row.y - 3, 25, 24); x += 27;
                bool over = Over(r);
                if (over) { Box(r, can ? sel : hover, 7); var t = tip.Split('\n'); tipAt = r; tipTitle = t[0]; tipSub = t.Length > 1 ? t[1] : null; }
                if (Paint) icon(new Rect(r.x + 1.5f, r.y + 1, 22, 22), over && can ? text : can ? muted : faint);
                EditorGUIUtility.AddCursorRect(r, can ? MouseCursor.Link : MouseCursor.Arrow);
                return GUI.Button(r, GUIContent.none, GUIStyle.none) && can;
            }
            if (Act(IconCopy, "Copy", true)) EditorGUIUtility.systemCopyBuffer = body ?? "";
            int me = chat.lines.FindLastIndex(index, x2 => x2.kind == LiveAgent.Kind.Me && !x2.queued && !x2.midRun);
            if (me >= 0 && Act(IconFork, "Fork", !busy))
                Later(() => { var err = LiveAgent.ForkAt(chat, me); if (err != null) LiveAgent.Say(chat, err); });
            var when = Ago(chat.lines[index]);
            if (when.Length > 0) GUI.Label(new Rect(x + 4, row.y, 160, 18), when, new GUIStyle(sSideSub) { fontSize = 11 });
        }

        // a change to the chat's lines from a button runs after this repaint (the loop drawing them must not see them change)
        void Later(System.Action a) { EditorApplication.delayCall += () => { a(); Repaint(); }; }

        Rect tipAt; string tipTitle, tipSub;
        // the hover card, drawn after all messages so nothing covers it
        void DrawTip(float maxX)
        {
            if (tipTitle == null || !Paint) return;
            // like Claude Code's: a raised card above the button — the title in the chat's size, a muted line under it; its own
            // fill and a visible edge, so it stands out over a message bubble (the bubble colour made it vanish there)
            bool d = EditorGUIUtility.isProSkin;
            var fill = d ? new Color(0.19f, 0.19f, 0.18f) : Color.white; var edge = d ? new Color(1, 1, 1, 0.12f) : new Color(0, 0, 0, 0.12f);
            var ts = new GUIStyle(sText) { fontSize = 13, wordWrap = true }; var ss = new GUIStyle(sSideSub) { fontSize = 12, wordWrap = true };
            float pad = 12, w = Mathf.Min(300, Mathf.Max(ts.CalcSize(new GUIContent(tipTitle)).x + pad * 2, tipSub != null ? 260 : 0));
            float th = ts.CalcHeight(new GUIContent(tipTitle), w - pad * 2), sh = tipSub != null ? ss.CalcHeight(new GUIContent(tipSub), w - pad * 2) : 0;
            float h = th + (sh > 0 ? sh + 4 : 0) + 18;
            var r = new Rect(Mathf.Max(4, Mathf.Min(tipAt.center.x - w / 2, maxX - w - 4)), tipAt.y - h - 6, w, h);
            Box(new Rect(r.x, r.y + 2, r.width, r.height + 2), new Color(0, 0, 0, d ? 0.35f : 0.12f), 10);   // a soft shadow
            Box(r, fill, 9); Frame(r, edge, 9, 1);
            GUI.Label(new Rect(r.x + pad, r.y + 9, w - pad * 2, th), tipTitle, ts);
            if (tipSub != null) GUI.Label(new Rect(r.x + pad, r.y + 13 + th, w - pad * 2, sh), tipSub, ss);
        }

        static string Ago(LiveAgent.Line l)
        {
            if (l.ticks <= 0) return l.at ?? "";
            var d = DateTime.Now - new DateTime(l.ticks);
            if (d.TotalSeconds < 60) return "just now";
            if (d.TotalMinutes < 60) return (int)d.TotalMinutes == 1 ? "1 minute ago" : $"{(int)d.TotalMinutes} minutes ago";
            if (d.TotalHours < 24) return (int)d.TotalHours == 1 ? "1 hour ago" : $"{(int)d.TotalHours} hours ago";
            return new DateTime(l.ticks).ToString("d MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        static void MarkIcon(Rect r, string kind, Color c) { if (kind == "pin") IconPin(r, c); else if (kind == "area") IconArea(r, c); else IconPath(r, c); }
        internal static void Reveal(string a)
        {
            if (ScenePins.IsRef(a)) { var sv = SceneView.lastActiveSceneView; if (sv) { sv.LookAt(ScenePins.FirstPoint(a)); sv.Focus(); } return; }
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
                float k = Mathf.Min(1, 480f / Mathf.Max(big.width, big.height));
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

        // the composer's + menu also hands the message to the person's own agent outside Unity (Claude Code, Claude Desktop, Cursor)
        void AttachMenu(Rect r) => AttachMenu(r, AddFiles, m =>
        {
            bool any = input.Trim().Length > 0 || attach.Count > 0;
            m.AddSeparator();
            m.AddItem("Copy for another agent", false, () => SendExternal(true), hint: any ? "Message and attachments, to paste in its chat" : "Type a message first", enabled: any);
            m.AddItem("Send via FlexLab MCP…", false, () => SendExternal(false), hint: any ? "Your agent outside Unity picks it up" : "Type a message first", enabled: any);
        });

        /// FlexLab AI's + menu, for any window that collects attachments (FlexLab MCP's too).
        internal static void AttachMenu(Rect r, Action<IEnumerable<string>> AddFiles, Action<FlexMenu> more = null)
        {
            var sel = SelectedObjects();
            bool pin = ScenePins.Now == ScenePins.Mode.Pin, sketch = ScenePins.Now == ScenePins.Mode.Sketch;
            var m = new FlexMenu();
            foreach (var (title, hint, enabled, on, act) in new List<(string, string, bool, bool, Action)>
            {
                (sel.Count > 0 ? $"Selected objects ({sel.Count})" : "Selected objects",
                    sel.Count > 0 ? string.Join(", ", sel.Take(3).Select(g => g.name)) + (sel.Count > 3 ? "…" : "")
                                  : "Nothing selected",
                    sel.Count > 0, false, () => AddFiles(sel.Select(LiveAgent.ObjectRef))),
                (null, null, false, false, null),
                ("Pins", "Mark spots in the Scene", true, pin,
                    () => ScenePins.Begin(pin ? ScenePins.Mode.None : ScenePins.Mode.Pin)),
                ("Sketch", "Draw a path or area in the Scene", true, sketch,
                    () => ScenePins.Begin(sketch ? ScenePins.Mode.None : ScenePins.Mode.Sketch)),
                (null, null, false, false, null),
                // the person's play, for the agent to replay (Hot.Replay / the `input` tool); the file is attached when it stops
                global::Hot.Recording()
                    ? ("Stop recording my input", "Attach what was recorded", true, true, () => { var f = global::Hot.StopRecording(); if (File.Exists(f)) AddFiles(new[] { f }); })
                    : ("Record my input", EditorApplication.isPlaying ? "Keys and mouse, while you play" : "In Play", EditorApplication.isPlaying, false, () => global::Hot.RecordInput()),
                ("File…", "Picture, document, model", true, false, () => { var f = EditorUtility.OpenFilePanel("Attach a file", "", ""); if (!string.IsNullOrEmpty(f)) AddFiles(new[] { f }); }),
                ("Folder…", "A whole folder", true, false, () => { var f = EditorUtility.OpenFolderPanel("Attach a folder", "", ""); if (!string.IsNullOrEmpty(f)) AddFiles(new[] { f }); }),
            })
                if (title == null) m.AddSeparator(); else m.AddItem(title, on, act, hint: hint, enabled: enabled);
            more?.Invoke(m);
            m.DropDown(r);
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
            var m = new FlexMenu();
            m.AddDisabledItem(new GUIContent("Model"));
            foreach (var v in LiveAgent.Models) m.AddItem(new GUIContent(LiveAgent.ModelTitle(v)), LiveAgent.Model == v, () => LiveAgent.Model = v);
            m.AddSeparator(""); m.AddHeader("Effort");
            for (int i = 0; i < LiveAgent.Efforts.Length; i++) { var v = LiveAgent.Efforts[i]; m.AddItem(new GUIContent(LiveAgent.EffortTitles[i]), LiveAgent.Effort == v, () => LiveAgent.Effort = v); }
            var older = LiveAgent.OlderModels();
            if (older.Count > 0) m.AddSeparator("");
            if (older.Count > 0) m.AddHeader("More models");
            foreach (var v in older) m.AddItem(new GUIContent(LiveAgent.ModelTitle(v)), LiveAgent.Model == v, () => LiveAgent.Model = v);
            m.DropDown(r);
        }
        static void AccessMenu(Rect r)
        {
            var m = new FlexMenu { numbered = true }; m.AddHeader("Mode");
            for (int i = 0; i < LiveAgent.Accesses.Length; i++)
            { var v = LiveAgent.Accesses[i]; m.AddItem(LiveAgent.AccessTitles[i], LiveAgent.Access == v, () => LiveAgent.Access = v, sub: LiveAgent.AccessTips[i], badge: i == 0 ? "Recommended" : null); }
            m.DropDown(r);
        }

        void Send()
        {
            // Groq: the words come only after the recording ends — stop it, wait for the text, then send everything
            if (FlexDictation.Active && FlexDictation.Batch) { sendAfterDictation = true; FlexDictation.Stop(); return; }
            var t = input.Trim(); if (t.Length == 0 && attach.Count == 0 && ScenePins.Marks.Count == 0) return;
            if (FlexDictation.Active) { dropDictation = true; FlexDictation.Stop(); }   // send right away, dictation goes off
            if (!LiveAgent.OnBranch(Chat) && !LiveAgent.BusyIn(Chat)) return;   // another branch's chat: read only
            TypingHold.Release();
            newFrom.Remove(Chat.id);   // a new message: the "New" line has done its job
            LiveAgent.Ask(Chat, t, attach.Concat(ScenePins.Marks.Select(ScenePins.Ref)).ToList()); input = ""; attach.Clear(); stick = true;
            ScenePins.Clear();   // the marks went with this message (its tiles); the next pin goes on from their numbers
            GUI.FocusControl(null); focusInput = true;   // so the field picks up the empty text
        }

        /// The draft and its attachments as a parcel for the person's outside agent (AgentInbox); the line for its chat goes to the clipboard.
        // ↗: the draft and its attachments copied for any agent's chat, or opened in FlexLab MCP
        void SendExternal(bool now)
        {
            if (FlexDictation.Active) { dropDictation = true; FlexDictation.Stop(); }
            var t = input.Trim(); if (t.Length == 0 && attach.Count == 0) return;
            TypingHold.Release();
            var items = attach.ToList();
            input = ""; attach.Clear();
            GUI.FocusControl(null); focusInput = true;
            if (!now) { AgentSendWindow.Open(t, items); return; }
            AgentInbox.Copy(t, items);
            ShowNotification(new GUIContent("Copied — paste it in your agent's chat"), 4);
        }

        // ── no Claude Code ──
        void Setup(Rect r, string problem)
        {
            float w = Mathf.Min(r.width - 32, 380);
            var places = ClaudeFind.Places; var note = ClaudeFind.ChooseNote;
            var mono = new GUIStyle(sMuted) { fontSize = 11, wordWrap = true };
            float full = places.Sum(p => mono.CalcHeight(new GUIContent(p), w - 30)) + 8;
            float listH = showSearched ? Mathf.Min(full, Mathf.Max(60, r.height - 380)) : 0;
            var card = new Rect(r.center.x - w / 2, Mathf.Max(24, r.center.y - 150 - listH / 2), w, 336 + listH);
            IconTube(new Rect(card.x, card.y, w, 50), accent, 44);
            GUI.Label(new Rect(card.x, card.y + 56, w, 22), "Claude Code not found", new GUIStyle(sTitle) { fontSize = 15, alignment = TextAnchor.MiddleCenter });
            var body = new GUIStyle(sMuted) { fontSize = 12, alignment = TextAnchor.UpperCenter, wordWrap = true };
            GUI.Label(new Rect(card.x, card.y + 84, w, 54), ClaudeFind.Searching ? "Looking…"
                : "Paste the prompt into your Claude Code — it connects itself.", body);
            float y = card.y + 142;
            if (Pill(new Rect(card.x + 20, y, w - 40, 34), copiedAt > EditorApplication.timeSinceStartup - 3 ? "Copied" : "Copy prompt", true))
            { EditorGUIUtility.systemCopyBuffer = ClaudeFind.ConnectPrompt; copiedAt = EditorApplication.timeSinceStartup; }
            y += 40;
            if (Pill(new Rect(card.x + 20, y, w - 40, 30), "Look again", false)) LiveAgent.LookAgain();
            y += 36;
            if (Pill(new Rect(card.x + 20, y, w - 40, 30), ClaudeFind.Choosing ? "Checking…" : "Choose claude…", false, "Pick the claude file", !ClaudeFind.Choosing)) ClaudeFind.Choose();
            y += 36;
            if (note.Length > 0) { GUI.Label(new Rect(card.x, y, w, 16), Fit(note, sMuted, w), new GUIStyle(sMuted) { fontSize = 11, alignment = TextAnchor.UpperCenter, normal = { textColor = text } }); y += 18; }
            // where FlexLab looked: collapsed; Copy to send it to whoever helps
            var fold = new Rect(card.x + 20, y, w - 90, 20);
            EditorGUIUtility.AddCursorRect(fold, MouseCursor.Link);
            IconChevron(new Rect(fold.x, fold.y + 2, 16, 16), muted, showSearched);
            GUI.Label(new Rect(fold.x + 16, fold.y + 2, fold.width - 16, 16), "Where FlexLab looked", new GUIStyle(sMuted) { fontSize = 11 });
            if (GUI.Button(fold, GUIContent.none, GUIStyle.none)) showSearched = !showSearched;
            if (showSearched && GUI.Button(new Rect(card.xMax - 66, y, 46, 20), "Copy", new GUIStyle(sBtn) { fontSize = 11, normal = { textColor = accent } }))
                EditorGUIUtility.systemCopyBuffer = ClaudeFind.Report;   // the whole list with folders and paths, for a bug report
            y += 24;
            if (!showSearched) return;
            var view = new Rect(card.x + 4, y, w - 8, listH);
            Box(view, field, 6);
            searchedScroll = GUI.BeginScrollView(view, searchedScroll, new Rect(0, 0, view.width - 16, full));
            float ly = 4;
            foreach (var p in places) { var lh = mono.CalcHeight(new GUIContent(p), w - 30); GUI.Label(new Rect(6, ly, w - 30, lh), p, mono); ly += lh; }
            GUI.EndScrollView();
        }
        bool showSearched; Vector2 searchedScroll; double copiedAt;
    }
}

namespace FlexLab.Live
{
    /// The permission mode picker of the chat, as in the Claude app: "Mode", each mode with a grey line under it, Auto marked Recommended, keys 1–5.
    /// Double-click on a Scene mark's tile: its own name ("Spawn"), used as @Spawn in the text.
    class RenameMark : PopupWindowContent
    {
        readonly ScenePins.Mark m; string text; bool focused;
        public RenameMark(ScenePins.Mark m) { this.m = m; text = m.name ?? ""; }
        public override Vector2 GetWindowSize() => new Vector2(200, 40);
        public override void OnGUI(Rect r)
        {
            FlexUI.Init();
            FlexUI.Box(r, FlexUI.bubble, 0); FlexUI.Frame(r, FlexUI.line, 0);
            var e = Event.current;
            if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)) { ScenePins.Rename(m, text); editorWindow.Close(); GUIUtility.ExitGUI(); }
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) { editorWindow.Close(); GUIUtility.ExitGUI(); }
            GUI.SetNextControlName("markName");
            text = EditorGUI.TextField(new Rect(8, 9, r.width - 16, 22), text);
            if (!focused) { focused = true; EditorGUI.FocusTextInControl("markName"); }
            if (text.Length == 0) GUI.Label(new Rect(12, 9, r.width - 24, 22), "Name  ·  Enter", FlexUI.S(12, FlexUI.faint, false, FontStyle.Normal, TextAnchor.MiddleLeft));
        }
        public override void OnClose() { if (text != (m.name ?? "")) ScenePins.Rename(m, text); }
    }

    /// A small hover card in its own little window, beside a row of a popup (a popup can't draw outside itself).
    class HoverTip : EditorWindow
    {
        static HoverTip one; string text;
        public static void Show(Rect row, string text)
        {
            FlexUI.Init();
            var c = new GUIContent(text);
            float w = Mathf.Min(260, Mathf.Ceil(FlexUI.S(12, FlexUI.text, false).CalcSize(c).x) + 24);   // one line when it fits
            float h = Mathf.Ceil(FlexUI.S(12, FlexUI.text, true).CalcHeight(c, w - 20)) + 14;
            Hide();   // a fresh little window for each item: a reused one kept its first size and cut the text
            one = CreateInstance<HoverTip>(); one.hideFlags = HideFlags.DontSave; one.text = text;
            var at = new Rect(row.xMax + 8, row.center.y - h / 2, w, h);
            one.minSize = one.maxSize = at.size; one.position = at;
            // Unity's own tooltip window: never takes focus, so the menu under it stays open
            var m = typeof(EditorWindow).GetMethod("ShowTooltip", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public, null, Type.EmptyTypes, null);
            if (m != null) m.Invoke(one, null); else one.ShowPopup();
            one.position = at;
        }
        public static void Hide() { if (one != null) one.Close(); one = null; }
        void OnGUI()
        {
            FlexUI.Init();
            var r = new Rect(0, 0, position.width, position.height);
            bool d = EditorGUIUtility.isProSkin;
            FlexUI.Box(r, d ? new Color(0.19f, 0.19f, 0.18f) : Color.white, 0); FlexUI.Frame(r, d ? new Color(1, 1, 1, 0.12f) : new Color(0, 0, 0, 0.12f), 0);
            GUI.Label(new Rect(10, 7, r.width - 20, r.height - 14), text, FlexUI.S(12, FlexUI.text, true));
        }
    }

    /// The "+" menu in FlexLab's style: short names; what an item does shows under the list while the mouse is on it.

}
