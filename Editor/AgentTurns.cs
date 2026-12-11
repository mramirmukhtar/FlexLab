using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// What an outside agent (Claude Code, Claude Desktop, Cursor, Codex through FlexLab's MCP) changed, turn by turn, for Rewind —
    /// FlexLab AI's own chats are recorded through their hooks; an outside agent has none. A turn is its calls with less than 90 s
    /// between them. Recorded: what each `run` and project tool changes (files and open scenes, as for FlexLab AI), and the files on
    /// disk that change between its calls (its own file edits) until 90 s after its last call. Edits the person makes in that time
    /// count too — the Rewind dialog lists every file before anything is put back.
    [InitializeOnLoad]
    public static class AgentTurns
    {
        public const string Chat = "external-agent";
        const double Gap = 90;
        const string Key = "FlexLab.Live.OutsideTurn";   // req|title|last call (ticks)|files snapshot|its time (ticks)

        static long req; static string title; static DateTime last;
        static int inFlight;   // its calls running now (an agent may call several at once): files are watched between calls only
        static RequestChanges.RunScope between;   // files changing between its calls

        static AgentTurns()
        {
            var p = SessionState.GetString(Key, "").Split('|');
            if (p.Length == 5 && long.TryParse(p[0], out req))
            {
                title = p[1]; last = new DateTime(long.Parse(p[2]), DateTimeKind.Utc);
                if (p[3].Length > 0) between = RequestChanges.BeginFiles(req, Chat, title, p[3], new DateTime(long.Parse(p[4]), DateTimeKind.Utc));
                // a call carried over this reload (run {play:true}) never reaches its End: watch its files from here on
                else if ((DateTime.UtcNow - last).TotalSeconds <= Gap) EditorApplication.delayCall += () => { if (between == null && inFlight == 0 && req != 0) { between = RequestChanges.BeginFiles(req, Chat, title); Save(); } };
            }
            EditorApplication.update += Tick;
        }

        static void Save() => SessionState.SetString(Key, req == 0 ? "" : $"{req}|{title}|{last.Ticks}|{between?.before ?? ""}|{between?.at.Ticks ?? 0}");

        /// The last outside turn (0: none yet).
        public static long Last => req;
        /// The turn now (after Begin), for a `run` to record its changes in.
        public static (string chat, long req, string title) Now => (Chat, req, title);

        /// An outside agent's tool call starts (main thread): its turn — a new one after a 90 s pause. What changed on disk since its last call is its.
        public static (string chat, long req, string title) Begin()
        {
            Close(); inFlight++;
            var now = DateTime.UtcNow;
            if (req == 0 || (now - last).TotalSeconds > Gap) { req = now.Ticks; title = "Outside agent " + DateTime.Now.ToString("HH:mm"); }
            last = now; Save();
            return (Chat, req, title);
        }

        /// A call that only reads (main thread): the turn goes on; files edited meanwhile are still watched — no new snapshot unless none is open.
        public static void Touch()
        {
            if (between != null && (DateTime.UtcNow - last).TotalSeconds <= Gap) { last = DateTime.UtcNow; Save(); return; }
            if (inFlight > 0) { last = DateTime.UtcNow; Save(); return; }   // another call of its runs: its scope records
            Begin(); End();
        }

        /// The call ended (main thread): files changing from now on are its own edits, until its next call or 90 s.
        public static void End()
        {
            if (inFlight > 0) inFlight--;
            if (req == 0) return;
            last = DateTime.UtcNow;
            Close();
            if (inFlight == 0) between = RequestChanges.BeginFiles(req, Chat, title);
            Save();
        }

        static void Close()
        {
            if (between == null) return;
            var s = between; between = null; Save();
            RequestChanges.EndRun(s);
        }

        static double nextTick;
        static void Tick()
        {
            if (between == null || EditorApplication.timeSinceStartup < nextTick) return;
            nextTick = EditorApplication.timeSinceStartup + 5;
            if ((DateTime.UtcNow - last).TotalSeconds > Gap) Close();
        }

        /// What the last outside turn changed, file by file — and with rewind: true, put back.
        public static (string text, bool error) Changes(bool rewind)
        {
            Close();   // its edits up to now count
            if (req == 0 || RequestChanges.Of(req) is not RequestChanges.Log log) return ("No outside agent's changes recorded in this Unity session.", false);
            var plan = RequestChanges.PlanUndo(log);
            var head = $"{log.title}{(log.undone ? " (rewound)" : "")}: {log.files.Count} file(s) changed";
            if (log.files.Count == 0) return (head + ".", false);
            if (!rewind) return (head + "\n" + string.Join("\n", log.files.Select(f => "- " + f.path)) + "\n\nRewinding it would:\n" + RequestChanges.Describe(plan) +
                "\n\nFiles the person edited during the turn are counted too: rewind only what they agree to.", false);
            if (log.undone) return (head + " — already rewound", true);
            var done = RequestChanges.Apply(log, plan, false);
            req = 0; Save();   // what comes next is a new turn
            return (head + "\nRewound:\n" + done, false);
        }

        /// The same for a window that asks by itself (the chat as a page: no dialog in Unity). What rewinding the last outside turn
        /// would do — a null title: nothing to rewind, and the text says so.
        internal static (string title, string msg) RewindQuestion()
        {
            Close();
            if (req == 0 || RequestChanges.Of(req) is not RequestChanges.Log log || log.files.Count == 0 || log.undone) return (null, "No outside agent's changes to rewind in this Unity session.");
            return ($"Rewind “{log.title}”?", RequestChanges.Describe(RequestChanges.PlanUndo(log)));
        }
        /// Rewinds the turn the question was about (its number). Null: done; else why not.
        internal static string RewindNow(long turn)
        {
            Close();
            if (req == 0 || req != turn || RequestChanges.Of(req) is not RequestChanges.Log log || log.files.Count == 0 || log.undone) return "The outside agent went on meanwhile: ask again.";
            var done = RequestChanges.Apply(log, RequestChanges.PlanUndo(log), false);
            req = 0; Save();
            FlexLog.Log("[flexlab] rewound the outside agent's last turn:\n" + done);
            return null;
        }

        /// Window menu: the person takes the outside agent's last turn back, after seeing what it does.
        public static void RewindAsk()
        {
            Close();
            if (req == 0 || RequestChanges.Of(req) is not RequestChanges.Log log || log.files.Count == 0 || log.undone)
            { EditorUtility.DisplayDialog("Rewind", "No outside agent's changes to rewind in this Unity session.", "OK"); return; }
            var plan = RequestChanges.PlanUndo(log);
            if (!EditorUtility.DisplayDialog($"Rewind “{log.title}”?", RequestChanges.Describe(plan), "Rewind", "Cancel")) return;
            var done = RequestChanges.Apply(log, plan, false);
            req = 0; Save();
            FlexLog.Log("[flexlab] rewound the outside agent's last turn:\n" + done);
        }
    }
}
