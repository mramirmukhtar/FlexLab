using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// PostToolUse events whose bookkeeping needs Unity's main thread (a shell command's changed files, for Rewind), kept on disk until
    /// it runs: the hook answers the agent at once, and a script reload, Play or a dialog in between can't drop them. The tools front
    /// appends here too while Unity's server is away (McpRelay~). Library/FlexLabLive/agent/hook-queue.jsonl, one event per line.
    static class HookQueue
    {
        static readonly string file = Path.GetFullPath(Path.Combine("Library", "FlexLabLive", "agent", "hook-queue.jsonl"));
        static readonly object gate = new();

        /// Any thread.
        public static void Add(JObject ev)
        {
            lock (gate)
                try { Directory.CreateDirectory(Path.GetDirectoryName(file)); File.AppendAllText(file, ev.ToString(Newtonsoft.Json.Formatting.None) + "\n"); }
                catch (Exception e) { FlexLog.LogWarning("[flexlab] hook queue: " + e.Message); }
        }

        static double nextLook;
        /// Main thread, every editor frame: once a second, what is waiting.
        public static void Tick()
        {
            if (EditorApplication.timeSinceStartup < nextLook) return;
            nextLook = EditorApplication.timeSinceStartup + 1;
            if (File.Exists(file)) Drain();
        }

        /// Main thread: every waiting event, once (the file is moved aside first, so the front's appends meanwhile start a new one).
        public static void Drain()
        {
            string[] lines;
            lock (gate)
            {
                if (!File.Exists(file)) return;
                var taken = file + ".taken";
                try { File.Delete(taken); File.Move(file, taken); lines = File.ReadAllLines(taken); File.Delete(taken); }
                catch { return; }
            }
            bool scenes = false;
            foreach (var line in lines.Where(l => l.Trim().Length > 0))
                try
                {
                    var ev = JObject.Parse(line);
                    var session = (string)ev["session_id"] ?? "";
                    if ((string)ev["tool_name"] == "Bash")
                    {
                        if (!scenes) { SceneDisk.Check(); scenes = true; }
                        RequestChanges.AfterShell(session);
                    }
                    else RequestChanges.AfterTool(session, AgentMcp.WrittenFiles(ev));
                }
                catch (Exception e) { FlexLog.LogWarning("[flexlab] request changes: " + e.Message); }
        }
    }
}
