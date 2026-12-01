using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live.Hot
{
    /// Errors and warnings Unity logged since the previous check, in the next check's result: an exception thrown every frame by
    /// new code, a missing reference, a shader error — CLI tools show the console with every command, and an agent shouldn't
    /// need a step of its own to find out. The same message counts once, with how many times it came.
    [InitializeOnLoad]
    public static class ConsoleWatch
    {
        const int MaxShown = 5;
        static readonly Dictionary<string, (LogType type, int count, string at)> seen = new();
        static readonly List<string> order = new();

        /// Set while a check's own lines run: what they log is already in the check's result.
        public static bool InCheck;

        static ConsoleWatch() => Application.logMessageReceived += OnLog;

        static void OnLog(string message, string stack, LogType type)
        {
            if (type == LogType.Log || InCheck || message.StartsWith("[hot]") || message.StartsWith("[live]")) return;
            var first = message.Split('\n')[0];
            if (seen.TryGetValue(first, out var s)) { seen[first] = (s.type, s.count + 1, s.at); return; }
            if (order.Count >= 200) return;
            seen[first] = (type, 1, Where(stack)); order.Add(first);
        }

        // the first line of the stack that is the project's own code: "Assets/Scripts/Portal.cs:120"
        static string Where(string stack)
        {
            var m = System.Text.RegularExpressions.Regex.Match(stack ?? "", @"\(at (Assets/[^:)]+:\d+)\)");
            return m.Success ? m.Groups[1].Value : "";
        }

        /// What came since the last call, as lines for a result ("" when the console stayed clean); then starts over.
        public static string Take()
        {
            if (order.Count == 0) return "";
            int errors = order.Count(k => seen[k].type != LogType.Warning), warnings = order.Count - errors;
            var sb = new StringBuilder($"console since the last check: {errors} error(s), {warnings} warning(s)\n");
            foreach (var k in order.OrderBy(k => seen[k].type == LogType.Warning).Take(MaxShown))
            {
                var (type, count, at) = seen[k];
                sb.AppendLine($"  {(type == LogType.Warning ? "warning" : "error")}{(count > 1 ? " ×" + count : "")}: {k}{(at.Length > 0 ? " — " + at : "")}");
            }
            if (order.Count > MaxShown) sb.AppendLine($"  … {order.Count - MaxShown} more different messages");
            seen.Clear(); order.Clear();
            return sb.ToString();
        }
    }
}
