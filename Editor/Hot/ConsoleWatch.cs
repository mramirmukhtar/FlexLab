using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live.Hot
{
    /// The console in a check's result, as two blocks: what was logged WHILE the check ran (each error with its moment on the check's
    /// clock, the wait it came in and the row it came before) and what came between checks. An error already seen before the check
    /// (a third-party one that spams every frame) is counted, not shown again. Plain logs the game wrote during the check are kept
    /// in a small ring for the `why:` block. The check's own lines are left out: its result has them already.
    [InitializeOnLoad]
    public static class ConsoleWatch
    {
        sealed class Entry { public LogType type; public int count, f, rows; public float t, tLast; public bool on; public string at, caller, wait; }
        static readonly Dictionary<string, Entry> during = new(), before = new();
        static readonly List<string> duringOrder = new(), beforeOrder = new();
        static readonly HashSet<string> known = new(), knownHit = new();
        static readonly List<(float t, int f, string line, int n)> ring = new();

        /// Set while a check's own lines run: what they log is already in the check's result.
        public static bool InCheck;

        static ConsoleWatch()
        {
            Application.logMessageReceived += OnLog;
            EditorApplication.playModeStateChanged += s => { if (s == PlayModeStateChange.EnteredPlayMode) known.Clear(); };
        }

        static void OnLog(string message, string stack, LogType type)
        {
            if (FlexLog.Replaying || message.StartsWith("[hot]") || message.StartsWith("[live]") || message.StartsWith("[flexlab]", System.StringComparison.OrdinalIgnoreCase)) return;   // FlexLab's own, not the game's
            var first = message.Split('\n')[0];
            bool running = HotReload.CheckOn;
            if (type == LogType.Log)
            {
                if (!running || InCheck) return;
                if (ring.Count > 0 && ring[ring.Count - 1].line == first) { var r = ring[ring.Count - 1]; ring[ring.Count - 1] = (r.t, r.f, r.line, r.n + 1); return; }
                ring.Add((global::Hot.World.T, global::Hot.World.F, first, 1));
                if (ring.Count > 40) ring.RemoveAt(0);
                return;
            }
            if (InCheck) return;
            if (!running) { known.Add(first); Add(before, beforeOrder, first, type, stack); return; }
            if (known.Contains(first)) { knownHit.Add(first); return; }
            Add(during, duringOrder, first, type, stack);
        }

        static void Add(Dictionary<string, Entry> d, List<string> order, string first, LogType type, string stack)
        {
            if (d.TryGetValue(first, out var e)) { e.count++; e.tLast = global::Hot.World.T; return; }
            if (order.Count >= 200) return;
            var (at, caller) = Where(stack);
            d[first] = new Entry { type = type, count = 1, at = at, caller = caller, t = global::Hot.World.T, tLast = global::Hot.World.T, f = global::Hot.World.F,
                                   on = global::Hot.World.On, rows = global::Hot.Checks.Count, wait = HotReload.WaitingFor };
            order.Add(first);
        }

        // the first frame of the stack that is the project's own code: ("Assets/Scripts/Portal.cs:120", "Portal.Update")
        static (string at, string caller) Where(string stack)
        {
            var m = System.Text.RegularExpressions.Regex.Match(stack ?? "", @"(?m)^([^\n(]+?) ?\([^\n]*?\) ?\(at (Assets/[^:)]+:\d+)\)");
            return m.Success ? (m.Groups[2].Value, m.Groups[1].Value.Trim().Replace(":", ".")) : ("", "");
        }

        static bool Error(Entry e) => e.type != LogType.Warning;
        /// New errors and exceptions logged while the current check ran (each time counted): Hot.Errors.
        public static int DuringErrors => during.Values.Where(Error).Sum(e => e.count);
        /// Different new errors logged while the check ran.
        public static int NewErrors => during.Values.Count(Error);

        static string Stamp(Entry e) => e.on ? $" {e.t:0.00}s f{e.f}" : "";

        /// Lines the game logged around a moment of the check (plain logs and errors, by time): for the `why:` block.
        public static IEnumerable<string> Around(float t, int beforeN = 6, int afterN = 2)
        {
            var all = ring.Select(r => (r.t, s: $"{r.t:0.00}s f{r.f} log{(r.n > 1 ? " ×" + r.n : "")}: {Cut(r.line)}"))
                .Concat(duringOrder.Select(k => during[k]).Where(e => e.on).Select(e => (e.t, s: $"{e.t:0.00}s f{e.f} {(Error(e) ? "error" : "warning")}{(e.count > 1 ? " ×" + e.count : "")}: {Cut(during.First(kv => kv.Value == e).Key)}{(e.at.Length > 0 ? " — " + e.at : "")}")))
                .OrderBy(x => x.t).ToList();
            return all.Where(x => x.t <= t + 0.05f).TakeLast(beforeN).Concat(all.Where(x => x.t > t + 0.05f).Take(afterN)).Select(x => x.s);
        }
        static string Cut(string s) => s.Length > 160 ? s.Substring(0, 160) + "…" : s;

        /// The two console blocks for a result ("" when the console stayed clean); then starts over.
        public static string Take()
        {
            var sb = new StringBuilder();
            if (duringOrder.Count > 0 || knownHit.Count > 0)
            {
                int errors = duringOrder.Count(k => Error(during[k])), warnings = duringOrder.Count - errors;
                sb.Append($"console during the check: {errors} new error(s), {warnings} warning(s)" + (knownHit.Count > 0 ? $" ({knownHit.Count} known from before the check left out)" : "") + "\n");
                var rows = global::Hot.Checks;
                foreach (var k in duringOrder.OrderBy(k => !Error(during[k])).ThenBy(k => during[k].t).Take(5))
                {
                    var e = during[k];
                    var where = e.at.Length > 0 ? " — " + e.at + (e.caller.Length > 0 ? " ← " + e.caller : "") : "";
                    var ctx = new List<string>();
                    if (!string.IsNullOrEmpty(e.wait)) ctx.Add("while waiting " + e.wait);
                    if (rows.Count > 0) ctx.Add(e.rows < rows.Count ? $"before row \"{rows[e.rows].name}\"" : "after the last row");
                    sb.AppendLine($"  {(Error(e) ? "error" : "warning")}{Stamp(e)}{(e.count > 1 ? $" ×{e.count} (last {e.tLast:0.0}s)" : "")}: {Cut(k)}{where}{(ctx.Count > 0 ? " — " + string.Join(", ", ctx) : "")}");
                }
                if (duringOrder.Count > 5) sb.AppendLine($"  … {duringOrder.Count - 5} more different messages");
            }
            if (beforeOrder.Count > 0)
            {
                int errors = beforeOrder.Count(k => Error(before[k])), warnings = beforeOrder.Count - errors;
                sb.Append($"console before the check (since the previous one): {errors} error(s), {warnings} warning(s)\n");
                foreach (var k in beforeOrder.OrderBy(k => !Error(before[k])).Take(3))
                {
                    var e = before[k];
                    sb.AppendLine($"  {(Error(e) ? "error" : "warning")}{(e.count > 1 ? " ×" + e.count : "")}: {Cut(k)}{(e.at.Length > 0 ? " — " + e.at : "")}");
                }
                if (beforeOrder.Count > 3) sb.AppendLine($"  … {beforeOrder.Count - 3} more different messages");
            }
            during.Clear(); duringOrder.Clear(); before.Clear(); beforeOrder.Clear(); knownHit.Clear(); ring.Clear();
            return sb.ToString();
        }
    }
}
