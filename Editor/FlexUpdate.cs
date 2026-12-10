using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    /// Updates of FlexLab. Installed from GitHub (Package Manager, git URL): on Unity start and every 6 hours it compares the
    /// installed commit with the newest one in the repository; when there is a newer one — "Update available" in FlexLab and
    /// FlexLab → Update FlexLab…; one click and Unity downloads it. Installed from a folder — no updates (copy the folder).
    [InitializeOnLoad]
    public static class FlexUpdate
    {
        /// The newer commit (short), or null.
        public static string Available { get; private set; }
        public static string Note { get; private set; } = "";
        public static event Action Changed;

        static Task<string> checking; static string url;
        /// Something is happening right now (for a "loading" line): checking the repository or downloading the update.
        public static bool Checking => checking != null;
        public static bool Updating { get; private set; }
        // kept across script reloads (otherwise every compile would check 20 s later)
        static double nextCheck { get => SessionState.GetFloat("FlexLab.Live.UpdateNext", 3); set => SessionState.SetFloat("FlexLab.Live.UpdateNext", (float)value); }   // each Unity start: in a few seconds
        static double lastCheck { get => SessionState.GetFloat("FlexLab.Live.UpdateLast", -999); set => SessionState.SetFloat("FlexLab.Live.UpdateLast", (float)value); }
        /// A FlexLab window opened: check now unless checked in the last 10 minutes.
        public static void CheckSoon() { if (EditorApplication.timeSinceStartup - lastCheck > 600) nextCheck = 0; }

        static readonly bool mac = Application.platform == RuntimePlatform.OSXEditor;   // read on the main thread
        static FlexUpdate()
        {
            EditorApplication.update += Tick;
            // Update pressed in Play: it runs once Play is over (and nobody is typing in the chat)
            EditorApplication.update += () =>
            {
                if (!AfterPlay || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || TypingHold.Holding) return;
                SessionState.SetBool(AfterPlayKey, false); Update();
            };
        }
        const string AfterPlayKey = "FlexLab.Live.UpdateAfterPlay";
        /// Update was pressed in Play: it waits for Play to end.
        public static bool AfterPlay => SessionState.GetBool(AfterPlayKey, false);

        /// "0.5.0 · a1b2c3d" — what is installed.
        public static string Installed
        {
            get
            {
                var p = Pkg();
                if (p == null) return "?";
                return p.version + (p.source == PackageSource.Git && p.git != null ? " · " + Short(p.git.hash) : p.source == PackageSource.Embedded ? " · in the project" : " · from a folder");
            }
        }

        static UnityEditor.PackageManager.PackageInfo Pkg() => UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(FlexUpdate).Assembly);
        static string Short(string h) => string.IsNullOrEmpty(h) ? "" : h.Length > 7 ? h.Substring(0, 7) : h;

        // ── what's new ──
        /// "0.6.0" — the installed version.
        public static string Version => Pkg()?.version ?? "";
        public class Entry { public string version, text; }
        /// CHANGELOG.md → entries ("## 0.6.0 — date" + lines), newest first.
        public static List<Entry> Parse(string md)
        {
            var list = new List<Entry>();
            foreach (var block in Regex.Split(md ?? "", @"^## ", RegexOptions.Multiline).Skip(1))
            {
                var lines = block.Split('\n');
                var ver = Regex.Match(lines[0], @"^\s*v?([0-9][0-9A-Za-z.\-]*)").Groups[1].Value;
                if (ver.Length > 0) list.Add(new Entry { version = ver, text = string.Join("\n", lines.Skip(1).Select(l => l.TrimEnd()).Where(l => l.Length > 0)) });
            }
            return list;
        }
        internal static int Cmp(string a, string b) => System.Version.TryParse(Regex.Replace(a, "[^0-9.].*$", ""), out var x) && System.Version.TryParse(Regex.Replace(b, "[^0-9.].*$", ""), out var y) ? x.CompareTo(y) : string.CompareOrdinal(a, b);
        static List<Entry> local; static string localFor;
        /// This package's CHANGELOG.md.
        public static List<Entry> Local
        {
            get
            {
                var p = Pkg(); var path = p != null ? Path.Combine(p.resolvedPath, "CHANGELOG.md") : null;
                if (localFor != path) { localFor = path; try { local = Parse(path != null && File.Exists(path) ? File.ReadAllText(path) : ""); } catch { local = new List<Entry>(); } }
                return local;
            }
        }
        /// What the new version brings (from GitHub with the person's gh login; empty if it couldn't be read).
        public static List<Entry> Coming { get; private set; } = new();
        static volatile List<Entry> comingReady;
        /// After an update: what's new since the version used before (shown once, until Seen()).
        public static List<Entry> JustUpdated
        {
            get
            {
                var seen = EditorPrefs.GetString("FlexLab.Live.SeenVersion", "");
                if (seen.Length == 0) { if (Version.Length > 0) EditorPrefs.SetString("FlexLab.Live.SeenVersion", Version); return new List<Entry>(); }
                return seen == Version ? new List<Entry>() : Local.Where(e => Cmp(e.version, seen) > 0 && Cmp(e.version, Version) <= 0).ToList();
            }
        }
        public static void Seen() { EditorPrefs.SetString("FlexLab.Live.SeenVersion", Version); Changed?.Invoke(); }

        /// "Check for updates" in the FlexLab window: check now; the window shows the result (Note) under the button, a new version as its banner.
        public static void CheckNow() { Asked = true; Check(); }
        /// The person pressed "Check for updates" — the window shows the result.
        public static bool Asked { get; private set; }
        public static bool UpToDate => Available == null && Note == "up to date";

        /// Look for a newer version now.
        public static void Check()
        {
            if (checking != null) return;
            var p = Pkg();
            if (p == null || p.source != PackageSource.Git || p.git == null)
            {
                Available = null;
                Note = p?.source == PackageSource.Embedded ? "installed inside the project — update by replacing the folder" : "installed from a folder — no updates from here";
                Changed?.Invoke();
                return;
            }
            url = ManifestUrl() ?? "";
            var m = Regex.Match(url, @"^(?<repo>[^?#]+)(\?[^#]*)?(#(?<ref>.+))?$");
            var repo = m.Groups["repo"].Value; var rf = m.Groups["ref"].Success ? m.Groups["ref"].Value : "HEAD";
            if (repo.StartsWith("git+")) repo = repo.Substring(4);   // Unity's "git+https://…" / "git+file://…" — plain git wants it without the prefix
            var have = p.git.hash ?? "";
            Note = "checking for updates…"; Changed?.Invoke();
            checking = Task.Run(() =>
            {
                if (Regex.IsMatch(rf, "^[0-9a-f]{7,40}$")) return "pinned";   // a fixed commit in the URL — not updated
                var (code, outp) = Git($"ls-remote {repo} {rf} {rf}^{{}}");
                if (code != 0) return "error " + outp.Trim().Split('\n')[0];
                var lines = outp.Split('\n').Select(l => l.Trim()).Where(l => l.Length >= 40).ToList();
                var line = lines.FirstOrDefault(l => l.EndsWith("^{}")) ?? lines.FirstOrDefault() ?? "";   // a tag: the commit it points to
                var head = line.Length >= 40 ? line.Substring(0, 40) : "";
                if (head.Length == 0) return "error no answer";
                if (have.Length == 0) return "error the installed version is unknown";
                return head.StartsWith(have) || have.StartsWith(head) ? "same" : "new " + head;
            });
        }

        static void Tick()
        {
            if (comingReady != null) { Coming = comingReady; comingReady = null; Changed?.Invoke(); }
            var now = EditorApplication.timeSinceStartup;
            if (now > nextCheck && checking == null) { nextCheck = now + 6 * 3600; lastCheck = now; Check(); }
            if (checking == null || !checking.IsCompleted) return;
            var r = checking.IsFaulted ? "error " + checking.Exception?.InnerException?.Message : checking.Result;
            checking = null;
            if (r.StartsWith("new ")) { Available = Short(r.Substring(4)); Note = "update available (" + Available + ")"; FetchComing(r.Substring(4)); }
            else { Available = null; Note = r == "same" ? "up to date" : r == "pinned" ? "pinned to one version in Packages/manifest.json" : "couldn't check for updates: " + r.Substring(Math.Min(6, r.Length)); }
            Changed?.Invoke();
        }

        /// Download the newest version (Unity Package Manager re-reads the git URL; scripts reload after).
        public static void Update()
        {
            if (string.IsNullOrEmpty(url)) url = ManifestUrl();
            if (string.IsNullOrEmpty(url)) return;
            if (EditorApplication.isPlayingOrWillChangePlaymode) { SessionState.SetBool(AfterPlayKey, true); Note = "updates when Play ends"; Changed?.Invoke(); return; }
            Note = "updating…"; Updating = true; Changed?.Invoke();
            var req = Client.Add(url);
            EditorApplication.CallbackFunction wait = null;
            wait = () =>
            {
                if (!req.IsCompleted) return;
                EditorApplication.update -= wait; Updating = false;
                Note = req.Status == StatusCode.Success ? "updated to " + req.Result.version : "update failed: " + req.Error?.message;
                if (req.Status == StatusCode.Success) Available = null;
                FlexLog.Log("[flexlab] " + Note); Changed?.Invoke();
            };
            EditorApplication.update += wait;
        }

        /// The new version's CHANGELOG.md from GitHub (private repository: through the person's gh login), entries newer than installed.
        static void FetchComing(string commit)
        {
            var m = Regex.Match(url ?? "", @"github\.com[/:]([^/]+)/([^/?#]+?)(\.git)?(\?path=([^#&]+))?(#|$)");
            var gh = FlexReport.Gh();
            if (!m.Success || gh == null) return;
            var repo = m.Groups[1].Value + "/" + m.Groups[2].Value; var dir = m.Groups[5].Success ? m.Groups[5].Value.Trim('/') + "/" : "";
            var have = Version;
            Task.Run(() =>
            {
                var psi = new ProcessStartInfo(gh, $"api \"repos/{repo}/contents/{dir}CHANGELOG.md?ref={commit}\" -H \"Accept: application/vnd.github.raw\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                psi.EnvironmentVariables["GH_PROMPT_DISABLED"] = "1";
                using var p = Process.Start(psi);
                var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } return new List<Entry>(); }
                return p.ExitCode == 0 ? Parse(o.Result).Where(x => Cmp(x.version, have) > 0).ToList() : new List<Entry>();
            }).ContinueWith(t => { if (!t.IsFaulted) comingReady = t.Result; });   // picked up on the main thread in Tick
        }

        static string ManifestUrl()
        {
            try
            {
                var j = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText("Packages/manifest.json"));
                return (string)j["dependencies"]?["com.flexlab.live"];
            }
            catch { return null; }
        }

        static (int, string) Git(string args)
        {
            var psi = new ProcessStartInfo(FlexSetup.Git, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";   // never hang on a password prompt
            if (mac) psi.EnvironmentVariables["PATH"] = (Environment.GetEnvironmentVariable("PATH") ?? "") + ":/opt/homebrew/bin:/usr/local/bin";
            using var p = Process.Start(psi);
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30000)) { try { p.Kill(); } catch { } return (-1, "timeout"); }
            return (p.ExitCode, o.Result + e.Result);
        }
    }
}
