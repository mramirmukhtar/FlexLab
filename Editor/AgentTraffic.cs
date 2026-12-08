using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;

namespace FlexLab.Live
{
    /// One Unity, several agents (FlexLab AI chats, the Claude app or a terminal through FlexLab MCP, the CLI): Unity's turns go one
    /// at a time, first come first served. A turn is everything a `run` does to the shared editor: compiling saved scripts first,
    /// entering or restarting Play, the check. Before, an agent's compile or Play restart came in the middle of another's check
    /// (it took the check lock only after those). A waiting call is told who is ahead and for how long.
    /// A turn whose own step reloads scripts (a compile, entering Play) keeps its place over the reload: the run carried over it
    /// comes back with the same token (or the same agent calls again), and nobody else starts for up to 60 s.
    [InitializeOnLoad]
    public static class AgentTraffic
    {
        sealed class Turn : IDisposable
        {
            public string token, name, what; public DateTime since = DateTime.UtcNow, asked = DateTime.UtcNow; public bool nested, keep;
            public readonly TaskCompletionSource<bool> go = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public void Dispose() { if (!nested) Release(this); }
        }

        static readonly object gate = new();
        static Turn holder;
        static readonly List<Turn> queue = new();
        static string reserved, reservedName; static DateTime reservedUntil;
        // token|name of the turn held now: a reload in the middle of it (its own compile or Play entry) keeps its place
        static readonly string File_ = Path.Combine("Library", "FlexLabLive", "turn.txt");

        static AgentTraffic()
        {
            try
            {
                var p = File.Exists(File_) ? File.ReadAllText(File_).Split('|') : new string[0];
                if (p.Length >= 2 && (DateTime.UtcNow - File.GetLastWriteTimeUtc(File_)).TotalMinutes < 10)
                { reserved = p[0]; reservedName = p[1]; reservedUntil = DateTime.UtcNow.AddSeconds(60); }
                File.Delete(File_);
            }
            catch { }
        }

        /// Someone's turn is running now.
        public static bool Busy { get { lock (gate) return holder != null; } }

        /// Wait for Unity's turn (any thread). null when it didn't come within `waitSeconds`: say so with Waiting(name).
        /// `token`: the same for a run carried over a script reload, so it doesn't queue behind itself.
        /// `keep`: its step may reload scripts and come back (a run): its place is kept over that reload.
        public static async Task<IDisposable> Take(string token, string name, string what, double waitSeconds, bool keep = false)
        {
            var me = new Turn { token = token, name = name, what = what, keep = keep };
            lock (gate)
            {
                if (holder != null && holder.token == token) return new Turn { token = token, nested = true };   // its own carried step
                queue.Add(me); Pump();
            }
            await Task.WhenAny(me.go.Task, Task.Delay(TimeSpan.FromSeconds(waitSeconds)));
            lock (gate)
            {
                if (me.go.Task.IsCompleted) return me;
                queue.Remove(me); Pump();
                return null;
            }
        }

        /// What the turn now does ("compiling scripts", "check"), for the waiting agents' answer.
        public static void Doing(string token, string what) { lock (gate) if (holder != null && holder.token == token) holder.what = what; }

        /// For a call that didn't get its turn: who is ahead and for how long.
        public static string Waiting(double waited) =>
            $"Not run yet: Unity is busy with another agent's turn ({Describe()}); this call waited {waited:0} s. Nothing of it ran. " +
            "Call it again with the same arguments (it queues again); meanwhile edit files or read with inspect / api.";

        /// "FlexLab AI “Sparks” — check, 38 s; then Claude app (FlexLab MCP), waiting 12 s"
        public static string Describe()
        {
            lock (gate)
            {
                var now = DateTime.UtcNow; var parts = new List<string>();
                if (holder != null) parts.Add($"{holder.name} — {holder.what}, {(now - holder.since).TotalSeconds:0} s");
                else if (reserved != null && now < reservedUntil) parts.Add($"{reservedName} — Unity reloads scripts for it");
                parts.AddRange(queue.Select(t => $"then {t.name}, waiting {(now - t.asked).TotalSeconds:0} s"));
                return parts.Count > 0 ? string.Join("; ", parts) : "free";
            }
        }

        static void Release(Turn t)
        {
            lock (gate)
            {
                if (holder != t) { queue.Remove(t); return; }
                holder = null;
                try { File.Delete(File_); } catch { }
                Pump();
            }
        }

        // under gate: the next turn starts (the reserved one first, while its place is kept)
        static void Pump()
        {
            if (holder != null || queue.Count == 0) return;
            Turn next;
            if (reserved != null && DateTime.UtcNow < reservedUntil)
            {
                next = queue.FirstOrDefault(t => t.token == reserved) ?? queue.FirstOrDefault(t => t.name == reservedName);   // carried, or the same agent calling again
                if (next == null)
                {   // its place is kept a while: look again when it runs out
                    var left = reservedUntil - DateTime.UtcNow;
                    Task.Delay(left + TimeSpan.FromMilliseconds(50)).ContinueWith(_ => { lock (gate) Pump(); });
                    return;
                }
            }
            else next = queue[0];
            reserved = null;
            queue.Remove(next); holder = next; next.since = DateTime.UtcNow;
            if (next.keep) try { Directory.CreateDirectory(Path.GetDirectoryName(File_)); File.WriteAllText(File_, next.token + "|" + next.name.Replace("|", "/")); } catch { }
            next.go.TrySetResult(true);
        }
    }
}
