using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;

namespace FlexLab.Live
{
    /// FlexLab's own files in Library/FlexLabLive grow with use (screenshots, chat media, scene backups, Rewind copies).
    /// Once per editor launch, a few seconds in, old ones are removed on a background thread.
    [InitializeOnLoad]
    static class DiskTidy
    {
        const int Days = 14;

        static DiskTidy()
        {
            if (SessionState.GetBool("flexlab-disk-tidy", false)) return;
            SessionState.SetBool("flexlab-disk-tidy", true);
            var root = Path.GetFullPath(Path.Combine("Library", "FlexLabLive"));
            System.Threading.Tasks.Task.Run(() => { System.Threading.Thread.Sleep(10000); try { Run(root); } catch { } });
        }

        static void Run(string root)
        {
            var old = DateTime.Now.AddDays(-Days);
            // screenshots: the newest 50, none older than the limit
            var shots = Path.Combine(root, "shots");
            if (Directory.Exists(shots))
                foreach (var f in new DirectoryInfo(shots).GetFiles().OrderByDescending(f => f.LastWriteTime).Where((f, i) => i >= 50 || f.LastWriteTime < old)) Del(f.FullName);
            // chat media: one folder per day
            Dirs(Path.Combine(root, "agent", "media"), d => d.LastWriteTime < old);
            // scene backups: the newest 10
            var backups = Path.Combine(root, "scene-backups");
            if (Directory.Exists(backups))
                foreach (var d in new DirectoryInfo(backups).GetDirectories().OrderByDescending(d => d.Name).Skip(10)) Del(d.FullName);
            // Rewind: logs older than the limit, then copies no log refers to (and that are a day old: a request may be recording now)
            var changes = Path.Combine(root, "agent", "changes"); var blobs = Path.Combine(changes, "blobs");
            if (!Directory.Exists(blobs)) return;
            var used = new HashSet<string>();
            foreach (var f in new DirectoryInfo(changes).GetFiles("*.json"))
            {
                if (f.LastWriteTime < old) { Del(f.FullName); continue; }
                foreach (Match m in Regex.Matches(File.ReadAllText(f.FullName), "[0-9a-f]{40}")) used.Add(m.Value);
            }
            var day = DateTime.Now.AddDays(-1);
            foreach (var b in new DirectoryInfo(blobs).GetFiles())
                if (!used.Contains(b.Name) && b.LastWriteTime < day) Del(b.FullName);
                else if (b.Length >= RequestChanges.PackFrom && b.Length > 4) Pack(b);   // copies kept before they were gzipped
        }

        static void Pack(FileInfo b)
        {
            try
            {
                var data = File.ReadAllBytes(b.FullName);
                if (RequestChanges.IsPacked(data)) return;
                var tmp = b.FullName + ".tmp";
                File.WriteAllBytes(tmp, RequestChanges.Pack(data));
                var t = b.LastWriteTime;
                File.Copy(tmp, b.FullName, true); File.Delete(tmp);
                File.SetLastWriteTime(b.FullName, t);
            }
            catch { }
        }

        static void Dirs(string dir, Func<DirectoryInfo, bool> drop)
        {
            if (Directory.Exists(dir)) foreach (var d in new DirectoryInfo(dir).GetDirectories().Where(drop)) Del(d.FullName);
        }

        static void Del(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path); } catch { }
        }
    }
}
