using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FlexLab.Live
{
    /// Shared bits of FlexLab AI's query tools (api, inspect, probe): output cap, vectors, references, C# source reading.
    static class AgentText
    {
        public const int Limit = 8000;

        /// The text, cut at about 8 KB on a line end, saying so and what to ask for instead.
        public static string Cap(StringBuilder sb, string hint)
        {
            if (sb.Length <= Limit) return sb.ToString().TrimEnd();
            var s = sb.ToString(0, Limit);
            var nl = s.LastIndexOf('\n');
            if (nl > Limit / 2) s = s.Substring(0, nl);
            return s.TrimEnd() + $"\n… cut at 8 KB of {sb.Length / 1024.0:0.#} KB" + (string.IsNullOrEmpty(hint) ? "" : " — " + hint);
        }

        public static string V(Vector3 v) => $"({v.x:0.##}, {v.y:0.##}, {v.z:0.##})";
        public static string V2(Vector2 v) => $"({v.x:0.##}, {v.y:0.##})";

        public static Vector3? Vec(JToken t)
        {
            if (t is JArray a && a.Count >= 3) return new Vector3((float)a[0], (float)a[1], (float)a[2]);
            if (t is JObject o && o["x"] != null) return new Vector3((float)o["x"], (float)(o["y"] ?? 0), (float)(o["z"] ?? 0));
            return null;
        }

        /// Where a referenced object lives: an asset path (with the sub-asset or the object inside a prefab), a hierarchy path, or a built-in.
        public static string Ref(Object o)
        {
            if (o == null) return "None";
            var go = o as GameObject ?? (o as Component)?.gameObject;
            var comp = o is Component c && !(o is Transform) ? $" ({o.GetType().Name})" : "";
            if (EditorUtility.IsPersistent(o))
            {
                var path = AssetDatabase.GetAssetPath(o);
                if (string.IsNullOrEmpty(path)) return o.name + " (" + o.GetType().Name + ")";
                if (path.StartsWith("Library/") || path.StartsWith("Resources/unity_builtin") || path == "Resources/unity_builtin_extra") return $"built-in {o.GetType().Name} “{o.name}”";
                if (go != null && go.transform.parent != null) return path + ":" + global::Hot.PathOf(go) + comp;
                if (go != null) return path + comp;
                return AssetDatabase.IsMainAsset(o) ? path : $"{path} › {o.name} ({o.GetType().Name})";
            }
            if (go != null) return global::Hot.PathOf(go) + comp;
            return $"{o.name} ({o.GetType().Name}, not saved)";
        }
    }

    /// Reads C# source as code: comments and string/char literals blanked out (same length, newlines kept), so braces and
    /// names can be matched on what the compiler sees.
    static class CsSource
    {
        static readonly Dictionary<string, (DateTime at, string text, string clean, int[] lineStarts)> cache = new();

        public static (string text, string clean, int[] lines) Read(string path)
        {
            DateTime at; try { at = File.GetLastWriteTimeUtc(path); } catch { return (null, null, null); }
            if (cache.TryGetValue(path, out var c) && c.at == at) return (c.text, c.clean, c.lineStarts);
            string text; try { text = File.ReadAllText(path); } catch { return (null, null, null); }
            var clean = Clean(text);
            var starts = new List<int> { 0 };
            for (int i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
            cache[path] = (at, text, clean, starts.ToArray());
            return (text, clean, starts.ToArray());
        }

        public static int LineOf(int[] starts, int offset)
        {
            int i = Array.BinarySearch(starts, offset);
            return (i >= 0 ? i : ~i - 1) + 1;
        }

        public static string Clean(string s)
        {
            var b = s.ToCharArray();
            int i = 0, n = s.Length;
            void Blank(int from, int to) { for (int k = from; k < to && k < n; k++) if (b[k] != '\n' && b[k] != '\r') b[k] = ' '; }
            while (i < n)
            {
                char ch = s[i];
                if (ch == '/' && i + 1 < n && s[i + 1] == '/') { int e = s.IndexOf('\n', i); if (e < 0) e = n; Blank(i, e); i = e; continue; }
                if (ch == '/' && i + 1 < n && s[i + 1] == '*') { int e = s.IndexOf("*/", i + 2, StringComparison.Ordinal); e = e < 0 ? n : e + 2; Blank(i, e); i = e; continue; }
                if (ch == '\'') { int e = i + 1; while (e < n && s[e] != '\'' && s[e] != '\n') e += s[e] == '\\' ? 2 : 1; Blank(i + 1, e); i = e + 1; continue; }
                if (ch == '"' || ((ch == '@' || ch == '$') && i + 1 < n && (s[i + 1] == '"' || (s[i + 1] is '@' or '$') && i + 2 < n && s[i + 2] == '"')))
                {
                    int q = s.IndexOf('"', i);
                    bool verbatim = s.Substring(i, q - i).Contains('@');
                    // raw string literal """…"""
                    if (q + 2 < n && s[q + 1] == '"' && s[q + 2] == '"') { int e = s.IndexOf("\"\"\"", q + 3, StringComparison.Ordinal); e = e < 0 ? n : e + 3; Blank(q, e); i = e; continue; }
                    int k = q + 1;
                    while (k < n)
                    {
                        if (!verbatim && s[k] == '\\') { k += 2; continue; }
                        if (s[k] == '"') { if (verbatim && k + 1 < n && s[k + 1] == '"') { k += 2; continue; } break; }
                        if (!verbatim && s[k] == '\n') break;
                        k++;
                    }
                    Blank(q + 1, k); i = k + 1; continue;
                }
                i++;
            }
            return new string(b);
        }

        /// The offset just after the brace that closes the one at `open` (or the text end).
        public static int Close(string clean, int open)
        {
            int depth = 0;
            for (int i = open; i < clean.Length; i++)
            {
                if (clean[i] == '{') depth++;
                else if (clean[i] == '}' && --depth == 0) return i + 1;
            }
            return clean.Length;
        }

        /// The end of a declaration that starts at `from`: its { } block, its `=> …;` or its `;`.
        public static int DeclEnd(string clean, int from)
        {
            int paren = 0;
            for (int i = from; i < clean.Length; i++)
            {
                char c = clean[i];
                if (c == '(' || c == '[') paren++;
                else if (c == ')' || c == ']') paren--;
                else if (paren == 0 && c == '{') return Close(clean, i);
                else if (paren == 0 && c == ';') return i + 1;
                else if (paren == 0 && c == '=' && i + 1 < clean.Length && clean[i + 1] == '>')
                {
                    int depth = 0;
                    for (int k = i + 2; k < clean.Length; k++)
                    {
                        if (clean[k] is '(' or '[' or '{') depth++;
                        else if (clean[k] is ')' or ']' or '}') depth--;
                        else if (clean[k] == ';' && depth <= 0) return k + 1;
                    }
                    return clean.Length;
                }
            }
            return clean.Length;
        }

        /// The /// lines just above a declaration line, as plain text (tags dropped, cref names kept).
        public static string Doc(string text, int[] starts, int line, int max)
        {
            var lines = new List<string>();
            for (int l = line - 1; l >= 1; l--)
            {
                int a = starts[l - 1], e = l < starts.Length ? starts[l] : text.Length;
                var t = text.Substring(a, e - a).Trim();
                if (t.StartsWith("///")) { lines.Insert(0, t.Substring(3).Trim()); continue; }
                if (t.StartsWith("[") && t.EndsWith("]")) continue;   // an attribute between the doc and the declaration
                break;
            }
            if (lines.Count == 0) return null;
            var s = string.Join(" ", lines);
            s = Regex.Replace(s, @"<(see|seealso|paramref|typeparamref)\s+(cref|name|langword)=""([^""]*)""\s*/>", m => m.Groups[3].Value.Split(':').Last());
            s = Regex.Replace(s, @"</?\w+[^>]*>", " ");
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return s.Length > max ? s.Substring(0, max - 1) + "…" : s;
        }
    }
}
