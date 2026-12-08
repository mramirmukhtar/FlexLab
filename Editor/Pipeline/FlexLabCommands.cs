// FlexLab commands for the Unity CLI: unity command flexlab <status|wait|run|undo|restart|shot>.
// Only present when the project has com.unity.pipeline. The agent gets the result right away, without polling files.
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FlexLab.Live.Hot;
using Unity.Pipeline.Commands;
using UnityEditor;

namespace FlexLab.Live.Pipeline
{
    static class FlexLabCommands
    {
        const string Group = "flexlab", RestartAtKey = "FlexLab.Cli.RestartAt";

        [Serializable] public class Result { public string kind; public string text; public bool playing; public bool hot; public bool idle; public bool canUndo; public int frame; }

        static string Kind(string text)
        {
            var line = (text ?? "").Split('\n')[0].Trim();
            var parts = line.Split(' ');
            return parts.Length > 1 ? parts[1] : "";
        }

        static Result Now(string text)
            => new Result { text = text, kind = Kind(text), playing = EditorApplication.isPlaying, hot = HotReload.Active, idle = HotReload.Idle, canUndo = HotReload.CanUndo, frame = UnityEngine.Time.frameCount };

        static ExitCode Out(CommandContext cmd, Result r)
        {
            cmd.Result.Write(r);
            return r.kind == "ERROR" || r.kind == "ROLLBACK" ? ExitCode.Failed : r.kind == "TIMEOUT" ? ExitCode.TimedOut : ExitCode.Success;
        }

        [CliGroupCommand(Group, "FlexLab: result of the last code edit (hot-status), whether Play is running, whether it can be undone", Effect = CommandEffect.ReadOnly)]
        internal static ExitCode Status(CommandContext cmd) => Out(cmd, Now(HotReload.StatusText()));

        /// Wait until saved files are applied in the game (or compiled outside Play) and return the result.
        [CliGroupCommand(Group, "FlexLab: wait until the edit is applied and return the result (OK/ERROR/RESTART/ROLLBACK)", Effect = CommandEffect.ReadOnly)]
        internal static async Task<ExitCode> Wait(CommandContext cmd,
            [CliArg("seconds", "How long to wait, in seconds (default 30)")] double seconds = 30)
        {
            var text = await Settle(cmd, seconds);
            if (text != null) return Out(cmd, Now(text));
            var r = Now(HotReload.StatusText()); r.kind = "TIMEOUT";
            return Out(cmd, r);
        }

        /// Saved files still being applied (in Play) or compiled (outside it): wait until they are, up to `seconds`.
        /// The status text, or null on timeout.
        static async Task<string> Settle(CommandContext cmd, double seconds)
        {
            var start = EditorApplication.timeSinceStartup;
            var before = Stamp();
            // A save does not reach the watcher instantly (in Play ~10–40 ms, then it is queued): give it a moment, then wait for quiet.
            double grace = EditorApplication.isPlaying ? 0.15 : 0.5;
            while (EditorApplication.timeSinceStartup - start < grace && Stamp() == before && (!EditorApplication.isPlaying || HotReload.Idle)) await Task.Yield();
            while (EditorApplication.timeSinceStartup - start < seconds && !cmd.CancellationToken.IsCancellationRequested)
            {
                var text = HotReload.StatusText();
                // in Play Unity holds its own compile until Play ends (isCompiling stays true): FlexLab applies the code itself
                bool busy = Kind(text) == "RESTARTING" || (EditorApplication.isPlaying ? !HotReload.Idle
                            : EditorApplication.isCompiling || EditorApplication.isUpdating);
                if (!busy) return text;
                await Task.Yield();
            }
            return null;
        }
        static DateTime lastRunStamp;

        static DateTime Stamp() { try { return File.GetLastWriteTimeUtc(HotReload.StatusFile); } catch { return default; } }

        [CliGroupCommand(Group, "FlexLab: run C# lines in the game (like run.cs) and return the result; yield return Hot.Until(...)/Hot.Step(n)/seconds to wait", Effect = CommandEffect.Additive)]
        internal static async Task<ExitCode> Run(CommandContext cmd,
            [CliArg("code", "C# lines (like a method body; return and yield return are allowed)")] string code = "",
            [CliArg("file", "Or a path to a file with these lines")] string file = "",
            [CliArg("everywhere", "Run for everyone in the FlexLab room (host and guests), answers by name")] bool everywhere = false)
        {
            if (string.IsNullOrWhiteSpace(code) && !string.IsNullOrEmpty(file)) code = File.ReadAllText(file);
            if (string.IsNullOrWhiteSpace(code)) { cmd.Log.Error("--code or --file is required"); return ExitCode.InvalidUsage; }
            // Unity's turn: not in the middle of an agent's compile, Play change or check (AgentTraffic)
            using var turn = await FlexLab.Live.AgentTraffic.Take(System.Guid.NewGuid().ToString("N"), "unity command flexlab run (CLI)", "run", 280);
            if (turn == null) { cmd.Log.Error(FlexLab.Live.AgentTraffic.Waiting(280)); return ExitCode.Failed; }
            // code just saved is applied first (no separate `flexlab wait`); a new outcome of that edit that isn't OK comes on top
            var status = await Settle(cmd, 30);
            string edit = "";
            if (status == null) edit = "code: still applying the last edit after 30 s — this check ran on the previous code\n";
            else if (Stamp() != lastRunStamp && Kind(status) != "OK") edit = "code: " + status.Trim() + "\n\n";
            lastRunStamp = Stamp();
            var text = everywhere ? await RemoteRun.Everywhere(code) : await HotReload.RunAsync(code);
            var r = Now(text);   // kind: the check's own outcome
            r.text = edit + text;
            cmd.Result.Write(r);
            return everywhere ? (text.Contains(" ERROR ") || text.Contains("did not answer") ? ExitCode.Failed : ExitCode.Success) : r.kind == "OK" ? ExitCode.Success : ExitCode.Failed;
        }

        [CliGroupCommand(Group, "FlexLab: undo the last code edit (files are restored, in the game right away) and return the result", Effect = CommandEffect.Destructive)]
        internal static async Task<ExitCode> Undo(CommandContext cmd)
        {
            if (!HotReload.CanUndo) { cmd.Log.Error("nothing to undo (undo works only for edits made in this Play)"); return ExitCode.NotFound; }
            HotReload.UndoLast();
            return await Wait(cmd, 30);
        }

        [CliGroupCommand(Group, "FlexLab: save everything to git — a local commit (never a push); works in Play too (what is done in the game is committed once more after Play); in a room only the host can", Effect = CommandEffect.Destructive)]
        internal static async Task<ExitCode> Commit(CommandContext cmd,
            [CliArg("message", "Commit message (default: a short list of what changed)")] string message = "",
            [CliArg("files", "Only these paths, comma-separated (one task's files; their .meta go along) — default: everything")] string files = "")
        {
            var only = string.IsNullOrWhiteSpace(files) || files.Trim() == "all" ? null : files.Split(',').Select(f => f.Trim().Replace('\\', '/')).Where(f => f.Length > 0)
                .SelectMany(f => f.EndsWith(".meta") || !(File.Exists(f + ".meta") || !File.Exists(f) && f.StartsWith("Assets/")) ? new[] { f } : new[] { f, f + ".meta" }).Distinct().ToList();
            var w0 = EditorApplication.timeSinceStartup;   // several commits sent at once: each waits for the one before
            while (FlexGit.Busy && EditorApplication.timeSinceStartup - w0 < 120) await Task.Delay(200);
            FlexGit.Save(string.IsNullOrWhiteSpace(message) ? null : message, only);
            var t0 = EditorApplication.timeSinceStartup;
            await Task.Delay(300);
            while (FlexGit.Busy && EditorApplication.timeSinceStartup - t0 < 180) await Task.Delay(200);
            var text = FlexGit.Last + (EditorApplication.isPlaying ? " (what is done in the game is committed again after Play)" : "");
            cmd.Result.Write(Now(text));
            return text.Contains("saved to git") || text.Contains("nothing new") ? ExitCode.Success : ExitCode.Failed;
        }

        [CliGroupCommand(Group, "FlexLab: restart Play keeping the game state (for a RESTART result); then flexlab wait", Effect = CommandEffect.Destructive)]
        internal static ExitCode Restart(CommandContext cmd)
        {
            // A restart reloads scripts, the CLI connection drops and the same command may arrive again: don't restart twice.
            var since = EditorApplication.timeSinceStartup - SessionState.GetFloat(RestartAtKey, -1000f);
            if (since < 30 || SessionState.GetBool("FlexLab.Hot.Reenter", false))
            {
                cmd.Result.Write(Now("restart already running or just done. Wait for it: unity command flexlab wait"));
                return ExitCode.Success;
            }
            if (!EditorApplication.isPlaying) { cmd.Log.Error("Play is not running"); return ExitCode.InvalidUsage; }
            SessionState.SetFloat(RestartAtKey, (float)EditorApplication.timeSinceStartup);
            // the person may be playing: a 10 s countdown with "Not now" first (then flexlab wait says "postponed")
            RestartPrompt.Ask("An AI change needs it.");
            cmd.Result.Write(Now("restart in 12 s unless the person presses Not now. Wait for it: unity command flexlab wait (\"postponed\" = don't restart, tell the person)"));
            return ExitCode.Success;
        }

        [CliGroupCommand(Group, "FlexLab: screenshot of the Game view with UI (HUD, menus) to Library/FlexLabLive/shots; --ui false for camera only", Effect = CommandEffect.ReadOnly)]
        internal static async Task<ExitCode> Shot(CommandContext cmd,
            [CliArg("name", "File name without .png")] string name = "shot",
            [CliArg("ui", "Include UI (default yes)")] bool ui = true)
        {
            var path = global::Hot.Shot(name, ui);
            if (!path.EndsWith(".png")) { cmd.Log.Error(path); return ExitCode.Failed; }
            var until = EditorApplication.timeSinceStartup + 3;
            while (!File.Exists(path) && EditorApplication.timeSinceStartup < until) await Task.Yield();
            if (!File.Exists(path)) { cmd.Log.Error("screenshot did not appear: " + path + " (Game view is closed or the game is paused)"); return ExitCode.Failed; }
            cmd.Result.Write(Now(path));
            return ExitCode.Success;
        }
    }
}
