using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;

namespace FlexLab.Live
{
    /// Which project files reference an asset (by its GUID): scenes, prefabs, materials, other assets — so a material or setting
    /// shared with another scene isn't changed for everyone when one object was meant. Files are read once and again only when
    /// they change, so asking again is cheap; scenes alone are quick enough for every request's project facts.
    static class AssetUsers
    {
        static readonly Regex Guid = new(@"guid: ([0-9a-f]{32})", RegexOptions.Compiled);
        static readonly string[] All = { ".unity", ".prefab", ".mat", ".asset", ".controller", ".overrideController", ".playable" };
        static readonly Dictionary<string, (DateTime at, HashSet<string> guids)> files = new();

        // the project's files that can reference assets, listed again at most every few seconds (many lookups in one request)
        static List<string> listed; static double listedAt = -100;
        static List<string> Listed()
        {
            if (listed != null && EditorApplication.timeSinceStartup - listedAt < 5) return listed;
            listed = Directory.EnumerateFiles("Assets", "*.*", SearchOption.AllDirectories).Where(f => All.Contains(Path.GetExtension(f))).ToList();
            listedAt = EditorApplication.timeSinceStartup;
            return listed;
        }

        /// Files other than the asset itself that reference it; scenesOnly — only .unity files.
        public static List<string> Of(string assetPath, bool scenesOnly = false)
        {
            var guid = AssetDatabase.AssetPathToGUID(assetPath);
            if (string.IsNullOrEmpty(guid)) return new List<string>();
            var exts = scenesOnly ? new[] { ".unity" } : All;
            var found = new List<string>();
            foreach (var f in Listed())
            {
                if (!exts.Contains(Path.GetExtension(f))) continue;
                var rel = f.Replace('\\', '/');
                if (rel == assetPath) continue;
                DateTime at;
                try { at = File.GetLastWriteTimeUtc(f); } catch { continue; }
                if (!files.TryGetValue(rel, out var e) || e.at != at)
                {
                    HashSet<string> g;
                    try { g = new HashSet<string>(Guid.Matches(File.ReadAllText(f)).Cast<Match>().Select(m => m.Groups[1].Value)); } catch { continue; }
                    files[rel] = e = (at, g);
                }
                if (e.guids.Contains(guid)) found.Add(rel);
            }
            return found;
        }
    }
}
