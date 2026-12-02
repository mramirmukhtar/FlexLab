using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace FlexLab.Live
{
    /// A serialized field an edit removed or renamed while prefabs and scenes still hold values for it: Unity drops those values
    /// silently. Said to the agent right after the edit, with where the values are and the fix ([FormerlySerializedAs]).
    static class FieldGuard
    {
        static readonly ConcurrentDictionary<string, HashSet<string>> before = new();   // full path → serialized fields before the edit
        static readonly Regex FieldLine = new(@"^\s*((?:\[[^\]]*\]\s*)*)(public|private|protected|internal)?\s*(?:new\s+)?[\w<>\[\],.?]+(?:\s*<[^>]*>)?\s+(\w+)\s*(?:=[^;]*)?;\s*(//.*)?$");
        static readonly Regex AttrOnly = new(@"^\s*(\[[^\]]*\]\s*)+$");

        /// The serialized fields of a C# file: public instance fields and [SerializeField] ones (not static, const, readonly, [NonSerialized]).
        static HashSet<string> Fields(string text)
        {
            var set = new HashSet<string>(); string attrs = "";
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (AttrOnly.IsMatch(line)) { attrs += line; continue; }
                var m = FieldLine.Match(line);
                if (m.Success && !Regex.IsMatch(line, @"\b(static|const|readonly|event|return|using|delegate)\b") && !line.Contains("("))
                {
                    var a = attrs + m.Groups[1].Value;
                    if (!a.Contains("NonSerialized") && (m.Groups[2].Value == "public" || a.Contains("SerializeField") || a.Contains("SerializeReference"))) set.Add(m.Groups[3].Value);
                }
                attrs = "";
            }
            return set;
        }

        /// Before the agent writes a .cs file (any thread).
        public static void Before(string full)
        {
            try { if (full.EndsWith(".cs") && File.Exists(full)) before[full] = Fields(File.ReadAllText(full)); } catch { }
        }

        /// After it (main thread): a warning when a removed field still has values in the project's assets, else null.
        public static string After(IEnumerable<string> fulls)
        {
            var notes = new List<string>();
            foreach (var full in fulls.Where(f => f.EndsWith(".cs")))
            {
                if (!before.TryRemove(full, out var was)) continue;
                string text; try { text = File.Exists(full) ? File.ReadAllText(full) : ""; } catch { continue; }
                var now = Fields(text);
                var kept = Regex.Matches(text, @"FormerlySerializedAs\(\s*""(\w+)""").Select(m => m.Groups[1].Value).ToHashSet();
                var gone = was.Where(f => !now.Contains(f) && !kept.Contains(f)).ToList();
                if (gone.Count == 0) continue;
                var rel = RequestChanges.Rel(full); if (rel == null) continue;
                var users = AssetUsers.Of(rel);
                foreach (var f in gone)
                {
                    var holders = users.Where(u => { try { return File.ReadAllText(u).Contains("\n  " + f + ":"); } catch { return false; } }).ToList();
                    if (holders.Count == 0) continue;
                    var added = now.Except(was).ToList();
                    notes.Add($"FlexLab: the serialized field `{f}` of {Path.GetFileName(full)} is gone, but {holders.Count} asset(s) hold values for it " +
                        $"({string.Join(", ", holders.Take(4).Select(Path.GetFileName))}{(holders.Count > 4 ? " …" : "")}) — Unity drops them silently. " +
                        (added.Count > 0 ? $"If you renamed it to `{added[0]}`, put [UnityEngine.Serialization.FormerlySerializedAs(\"{f}\")] on it; " : "Put the field back; ") +
                        "if dropping those values is really meant, say so in your answer.");
                }
            }
            return notes.Count == 0 ? null : string.Join("\n", notes);
        }
    }
}
