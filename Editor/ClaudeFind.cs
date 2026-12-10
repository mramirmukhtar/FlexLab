using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    /// Where the person's Claude Code is. In order: the file they chose ("Choose claude…"), the command line installs (native
    /// installer, npm, Homebrew, WinGet, node version managers), the Claude app's own copy, the copy inside the VS Code / Cursor /
    /// Windsurf extension, and last the person's own shell (`where` in cmd and PowerShell with the PATH from the registry on
    /// Windows — Unity's own PATH can be older than the install; a login shell on a Mac). The shells are slow, so they run once
    /// in the background (again on "Look again"). What was looked at is kept for the not-found card and logged once with [live].
    [InitializeOnLoad]
    public static class ClaudeFind
    {
        const string ChosenKey = "FlexLab.Live.ClaudeChosen", LoggedKey = "FlexLab.Live.ClaudeLogged";
        static bool win => Application.platform == RuntimePlatform.WindowsEditor;

        /// A search: what was found, and every place looked at as a short line ("npm — no") plus the same line with its
        /// folders and paths (for Copy and the Console).
        public class Result
        {
            public string path, via; public bool shells;
            public readonly List<string> places = new(), report = new();
            public void Add(string text, string detail = null) { places.Add(text); report.Add(string.IsNullOrEmpty(detail) ? text : text + ": " + detail); }
        }

        /// The places looked at by the latest search, short lines ("npm — no") for the not-found card.
        public static List<string> Places => (deep ?? quick)?.places ?? new List<string>();
        /// The same with folders and paths, one line each — what Copy puts on the clipboard for a bug report.
        public static string Report => "Claude Code not found by FlexLab (" + Application.platform + "). Where it looked:\n" + string.Join("\n", (deep ?? quick)?.report ?? new List<string>());
        /// The shells are still being asked.
        public static bool Searching => deepTask != null;
        /// Why the chosen file wasn't taken, or "" — shown under "Choose claude…".
        public static string ChooseNote { get; private set; } = "";
        public static bool Choosing { get; private set; }

        static string chosen;   // read on the main thread (EditorPrefs), used by background searches
        static Result quick, deep;
        static Task<Result> deepTask;

        static ClaudeFind()
        {
            chosen = EditorPrefs.GetString(ChosenKey, "");
            EditorApplication.update += Tick;
        }

        // ── connected by the person's own Claude Code: it writes its path into ~/.flexlab/claude-code.json (ConnectPrompt says how) ──
        const string HintSeenKey = "FlexLab.Live.ClaudeHintSeen";
        public static string HintFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".flexlab", "claude-code.json");
        /// What the person pastes into their Claude Code (VS Code, the Claude app, a terminal) to connect it to FlexLab.
        public static string ConnectPrompt =>
            "Connect FlexLab to you. FlexLab is a Unity package that runs your Claude Code from inside Unity; it needs the path of your Claude Code program.\n" +
            "1. Find the full path of the Claude Code program you are running in right now (whatever app hosts you: a terminal, the Claude app, " +
            "VS Code, Cursor, Windsurf, Antigravity, JetBrains…): the environment variable CLAUDE_CODE_EXECPATH if it is set; otherwise the executable " +
            "of your own running process (walk up your parent processes to the one named claude / claude.exe: `ps -o pid=,ppid=,comm=` on macOS, " +
            "Get-CimInstance Win32_Process … ExecutablePath on Windows); last, `which claude` / `where claude` (claude.exe or claude.cmd).\n" +
            "2. Check it: run it with --version — it must print \"(Claude Code)\".\n" +
            "3. Write {\"path\": \"<that full path>\"} into " + (win ? "%USERPROFILE%\\.flexlab\\claude-code.json" : "~/.flexlab/claude-code.json") +
            " (create the folder; valid JSON, backslashes escaped).\n" +
            "4. Answer \"FlexLab connected\" — Unity picks it up by itself in a few seconds.";
        static double hintAt;
        static void Hint()
        {
            if (EditorApplication.timeSinceStartup < hintAt) return;
            hintAt = EditorApplication.timeSinceStartup + 2;
            try
            {
                if (!File.Exists(HintFile)) return;
                var t = File.GetLastWriteTimeUtc(HintFile).Ticks.ToString();
                if (EditorPrefs.GetString(HintSeenKey, "") == t) return;
                EditorPrefs.SetString(HintSeenKey, t);
                var m = Regex.Match(File.ReadAllText(HintFile), @"""path""\s*:\s*""((?:[^""\\]|\\.)*)""");
                if (!m.Success) { FlexLog.LogWarning("[live] " + HintFile + " has no \"path\""); return; }
                var path = Regex.Unescape(m.Groups[1].Value).Trim();
                if (path == chosen && File.Exists(path)) return;
                FlexLog.Log("[live] your Claude Code connected FlexLab: " + path);
                Use(path);   // checked with --version, then remembered like a chosen file
                EditorApplication.delayCall += () => FlexConnect.Auto("your Claude Code connected");   // and it gets FlexLab's tools in this project
            }
            catch (Exception e) { FlexLog.LogWarning("[live] couldn't read " + HintFile + ": " + e.Message); }
        }

        static void Tick()
        {
            Hint();
            if (deepTask == null || !deepTask.IsCompleted) return;
            deep = deepTask.IsFaulted ? null : deepTask.Result; deepTask = null;
            if (deep != null) Log(deep);
            LiveAgent.Recheck();
        }

        /// Claude Code's path, or null. Fast: files only; the shells' answer joins once it is in.
        public static string Find()
        {
            quick = Search(false);
            if (quick.path != null) { Log(quick); return quick.path; }
            if (deep != null) return deep.path;
            deepTask ??= Task.Run(() => Search(true));
            return null;
        }

        /// "Look again": everything, the shells too, and the result goes to the Console again.
        public static void Again() { deep = null; SessionState.SetBool(LoggedKey, false); }

        /// The whole search now, shells included (blocking; for checks off the main thread).
        public static Result Search(bool shells)
        {
            var r = new Result { shells = shells };
            bool fake = FlexSetup.FakeMissing.Split(',').Select(s => s.Trim()).Contains("claude");
            if (!string.IsNullOrEmpty(chosen))
            {
                if (File.Exists(chosen)) { r.path = chosen; r.via = "the file you chose"; r.Add("the file you chose — found", chosen); return r; }
                r.Add("the file you chose — it's gone", chosen);
            }
            if (fake) r.Add("test mode: found ones are ignored", "FLEXLAB_SETUP_FAKE=claude");
            bool Hit(string file, string via)
            {
                if (r.path != null || string.IsNullOrEmpty(file) || !File.Exists(file)) return false;
                if (fake) { if (!r.report.Contains(via + " — found, ignored (test): " + file)) r.Add(via + " — found, ignored (test)", file); return false; }
                r.path = file; r.via = via; return true;
            }
            try { if (win) SearchWindows(r, Hit, shells); else SearchMac(r, Hit, shells); }
            catch (Exception e) { r.Add("search stopped", e.Message); }
            return r;
        }

        // ── Windows ──

        static void SearchWindows(Result r, Func<string, string, bool> hit, bool shells)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var names = new[] { "claude.exe", "claude.cmd" };   // npm also leaves claude (a sh script) and claude.ps1: not runnable here

            bool InDirs(string place, IEnumerable<string> dirs)
            {
                var list = dirs.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => Environment.ExpandEnvironmentVariables(d.Trim().Trim('"'))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var d in list) foreach (var n in names) { string p; try { p = Path.Combine(d, n); } catch { continue; } if (hit(p, place)) { r.Add(place + " — found", p); return true; } }
                r.Add(place + (list.Count == 0 ? " — not installed" : " — no"), string.Join("; ", list));
                return false;
            }
            // 1. PATH: Unity's own, then the current one from the registry (an install after Windows sign-in or Unity start isn't in Unity's)
            if (InDirs("PATH of Unity", Split(Environment.GetEnvironmentVariable("PATH")))) return;
            if (InDirs("PATH of your account", Split(Env("Path", EnvironmentVariableTarget.User)))) return;
            if (InDirs("PATH of Windows", Split(Env("Path", EnvironmentVariableTarget.Machine)))) return;
            // 2. the command line installs
            if (InDirs("native installer", new[] { Path.Combine(home, ".local", "bin") })) return;
            if (InDirs("npm", new[] { Path.Combine(appData, "npm") })) return;
            var nvmHome = Env("NVM_HOME") ?? Path.Combine(appData, "nvm");
            if (InDirs("nvm-windows", new[] { Env("NVM_SYMLINK"), Path.Combine(programFiles, "nodejs") }.Concat(Subdirs(nvmHome, "v*")))) return;
            if (InDirs("fnm", Subdirs(Path.Combine(appData, "fnm", "node-versions"), "*").Select(d => Path.Combine(d, "installation")))) return;
            if (InDirs("Volta, Scoop, pnpm, Bun", new[] { Path.Combine(local, "Volta", "bin"), Path.Combine(home, "scoop", "shims"), Path.Combine(local, "pnpm"), Path.Combine(home, ".bun", "bin") })) return;
            if (InDirs("older installs", new[] { Path.Combine(home, ".claude", "local"), Path.Combine(local, "Programs", "claude"), Path.Combine(local, "Programs", "Claude Code") })) return;
            if (InDirs("WinGet links", new[] { Path.Combine(local, "Microsoft", "WinGet", "Links"), Path.Combine(programFiles, "WinGet", "Links") })) return;
            if (Newest(r, hit, "WinGet packages", Subdirs(Path.Combine(local, "Microsoft", "WinGet", "Packages"), "Anthropic.ClaudeCode*"), "claude.exe", f => true)) return;
            // 3. the Claude app keeps its own Claude Code in claude-code\<version>\ (the app itself is also claude.exe: never that one).
            // An app from the Microsoft Store / MSIX has its AppData redirected under Packages\Claude_…\LocalCache.
            var appRoots = new List<string> { Path.Combine(appData, "Claude", "claude-code"), Path.Combine(local, "Claude", "claude-code"), Path.Combine(local, "AnthropicClaude", "claude-code") };
            foreach (var pkg in Subdirs(Path.Combine(local, "Packages"), "*Claude*"))
                appRoots.Add(Path.Combine(pkg, "LocalCache", "Roaming", "Claude", "claude-code"));
            appRoots.AddRange(DirsNamed(Path.Combine(local, "AnthropicClaude"), "claude-code", 4));
            if (Newest(r, hit, "Claude app", appRoots, "claude.exe", f => f.IndexOf("claude-code", StringComparison.OrdinalIgnoreCase) >= 0)) return;
            // 4. the Claude Code extension of VS Code, Cursor, Windsurf…: resources\native-binary\claude.exe
            if (Extensions(r, hit, home, "claude.exe")) return;
            if (!shells) return;
            // 5. ask Windows itself, with the PATH as it is now (the registry), as a new terminal would see it
            var fresh = string.Join(";", Split(Environment.GetEnvironmentVariable("PATH")).Concat(Split(Env("Path", EnvironmentVariableTarget.User))).Concat(Split(Env("Path", EnvironmentVariableTarget.Machine))).Distinct(StringComparer.OrdinalIgnoreCase));
            if (Ask(r, hit, "cmd: where claude", "cmd.exe", "/d /c where claude", fresh)) return;
            // PowerShell with the person's profile (fnm and the like put node on PATH there)
            Ask(r, hit, "PowerShell", "powershell.exe",
                "-NoLogo -NonInteractive -Command \"Get-Command claude -All -ErrorAction SilentlyContinue | Where-Object CommandType -eq 'Application' | ForEach-Object Source\"", fresh);
        }

        // ── Mac (and Linux) ──

        static void SearchMac(Result r, Func<string, string, bool> hit, bool shells)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            bool InDirs(string place, IEnumerable<string> dirs)
            {
                var list = dirs.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct().ToList();
                foreach (var d in list) if (hit(Path.Combine(d, "claude"), place)) { r.Add(place + " — found", r.path); return true; }
                r.Add(place + (list.Count == 0 ? " — not installed" : " — no"), string.Join("; ", list));
                return false;
            }
            string H(string p) => Path.Combine(home, p);
            if (InDirs("PATH of Unity", Split(Environment.GetEnvironmentVariable("PATH")))) return;
            if (InDirs("native installer", new[] { H(".local/bin") })) return;
            if (InDirs("Homebrew", new[] { "/opt/homebrew/bin", "/usr/local/bin" })) return;
            if (InDirs("npm", new[] { H(".npm-global/bin"), H(".npm/bin"), H(".claude/local"), H(".yarn/bin") })) return;
            if (InDirs("nvm", Subdirs(H(".nvm/versions/node"), "*").Select(d => Path.Combine(d, "bin")).OrderByDescending(VersionOf))) return;
            if (InDirs("fnm", new[] { H(".local/share/fnm/node-versions"), H("Library/Application Support/fnm/node-versions"), H(".fnm/node-versions") }
                .SelectMany(d => Subdirs(d, "*")).Select(d => Path.Combine(d, "installation", "bin")).OrderByDescending(VersionOf))) return;
            if (InDirs("Volta, asdf, mise, pnpm, Bun", new[] { H(".volta/bin"), H(".asdf/shims"), H(".local/share/mise/shims"), H("Library/pnpm"), H(".bun/bin") })) return;
            // the Claude app: claude-code/<version>/<build>/claude.app/Contents/MacOS/claude
            if (Newest(r, hit, "Claude app", new[] { H("Library/Application Support/Claude/claude-code") }, "claude", f => f.Contains("/MacOS/") || f.Contains("/bin/"))) return;
            if (Extensions(r, hit, home, "claude")) return;
            if (!shells) return;
            // the person's own shell: where `claude` works in their terminal (login + interactive: their rc files set PATH)
            var shell = Environment.GetEnvironmentVariable("SHELL");
            var tried = new List<string>();
            foreach (var sh in new[] { shell, "/bin/zsh", "/bin/bash" })
            {
                if (string.IsNullOrEmpty(sh) || !File.Exists(sh) || tried.Contains(sh)) continue;
                tried.Add(sh);
                var args = sh.EndsWith("fish") ? "-l -c \"command -v claude\"" : "-lic \"command -v claude\"";
                if (Ask(r, hit, Path.GetFileName(sh) + " in a terminal", sh, args, null)) return;
            }
        }

        // ── shared ──

        /// The editors' extension folders: <editor>/extensions/anthropic.claude-code-<version>-<platform>/resources/native-binary/claude.
        static bool Extensions(Result r, Func<string, string, bool> hit, string home, string exe)
        {
            // every editor built on VS Code keeps its extensions in ~/.<editor>/extensions (VS Code, Cursor, Windsurf, Antigravity, Kiro, Trae…):
            // all of them are looked at, not a fixed list
            var editors = new[] { ".vscode", ".vscode-insiders", ".vscode-oss", ".cursor", ".windsurf", ".antigravity", ".kiro", ".trae", ".positron" }
                .Concat(Subdirs(home, ".*").Where(d => Directory.Exists(Path.Combine(d, "extensions"))).Select(Path.GetFileName)).Distinct();
            var exts = editors.SelectMany(e => Subdirs(Path.Combine(home, e, "extensions"), "anthropic.claude-code-*")).OrderByDescending(VersionOf).ToList();
            foreach (var d in exts)
                if (hit(Path.Combine(d, "resources", "native-binary", exe), EditorOf(d) + " extension")) { r.Add(r.via + " — found", r.path); return true; }
            // another layout in a future version: any claude binary in it outside node_modules and the web view
            foreach (var d in exts)
            {
                string f = null;
                try { f = Directory.EnumerateFiles(d, exe, SearchOption.AllDirectories).FirstOrDefault(p => !p.Contains("node_modules") && !p.Contains("webview")); } catch { }
                if (f != null && hit(f, EditorOf(d) + " extension")) { r.Add(r.via + " — found", r.path); return true; }
            }
            r.Add("VS Code / Cursor extension — " + (exts.Count == 0 ? "not installed" : "no claude in it"), string.Join("; ", exts));
            return false;
        }
        static string EditorOf(string extDir) => Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(extDir))).TrimStart('.') switch
        { "vscode" => "VS Code", "vscode-insiders" => "VS Code Insiders", "cursor" => "Cursor", "windsurf" => "Windsurf", var x => x };

        /// The newest claude binary under these folders (versions are folder names; newest version first).
        static bool Newest(Result r, Func<string, string, bool> hit, string place, IEnumerable<string> roots, string exe, Func<string, bool> ok)
        {
            var list = roots.Where(Directory.Exists).Distinct().ToList();
            foreach (var root in list)
            {
                List<string> files;
                try { files = Directory.EnumerateFiles(root, exe, SearchOption.AllDirectories).Where(ok).OrderByDescending(VersionOf).ThenByDescending(File.GetLastWriteTimeUtc).ToList(); }
                catch { continue; }
                foreach (var f in files) if (hit(f, place)) { r.Add(place + " — found", f); return true; }
            }
            r.Add(place + (list.Count == 0 ? " — not installed" : " — no claude in it"), string.Join("; ", list));
            return false;
        }

        /// Run a shell question and take the first line that is a file (an alias `claude=…` too). Waits up to 8 s.
        static bool Ask(Result r, Func<string, string, bool> hit, string place, string file, string args, string path)
        {
            try
            {
                var psi = new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                if (path != null) psi.EnvironmentVariables["PATH"] = path;
                using var p = Process.Start(psi);
                p.StandardInput.Close();
                var read = p.StandardOutput.ReadToEndAsync(); p.StandardError.ReadToEndAsync();
                if (!read.Wait(8000)) { try { p.Kill(); } catch { } r.Add(place + " — no answer in 8 s"); return false; }
                foreach (var raw in read.Result.Split('\n').Select(l => l.Trim()))
                {
                    var line = raw;
                    var alias = Regex.Match(line, @"^alias claude=['""]?(.+?)['""]?$");
                    if (alias.Success) line = alias.Groups[1].Value.Replace("~", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Split(' ')[0];
                    if (win && !Regex.IsMatch(line, @"\.(exe|cmd)$", RegexOptions.IgnoreCase)) continue;
                    if (hit(line, place)) { r.Add(place + " — found", line); return true; }
                }
                r.Add(place + " — no", file + " " + args);
            }
            catch (Exception e) { r.Add(place + " — couldn't ask", e.Message); }
            return false;
        }

        static string Env(string name, EnvironmentVariableTarget target = EnvironmentVariableTarget.Process)
        { try { var v = Environment.GetEnvironmentVariable(name, target); return string.IsNullOrEmpty(v) ? null : v; } catch { return null; } }
        static IEnumerable<string> Split(string path) => (path ?? "").Split(Path.PathSeparator).Where(d => d.Trim().Length > 0);
        static IEnumerable<string> Subdirs(string dir, string pattern)
        { try { return Directory.Exists(dir) ? Directory.GetDirectories(dir, pattern) : Array.Empty<string>(); } catch { return Array.Empty<string>(); } }
        static IEnumerable<string> DirsNamed(string root, string name, int depth)
        {
            if (depth < 0 || !Directory.Exists(root)) yield break;
            foreach (var d in Subdirs(root, "*"))
            {
                if (string.Equals(Path.GetFileName(d), name, StringComparison.OrdinalIgnoreCase)) { yield return d; continue; }
                foreach (var x in DirsNamed(d, name, depth - 1)) yield return x;
            }
        }
        /// 2.1.332 from a path with a version in it (for "newest first"); 0.0 when there is none.
        static Version VersionOf(string path)
        {
            var m = Regex.Matches(path ?? "", @"(\d+)\.(\d+)\.(\d+)");
            if (m.Count == 0) return new Version(0, 0);
            var g = m[m.Count - 1].Groups;
            try { return new Version(int.Parse(g[1].Value), int.Parse(g[2].Value), int.Parse(g[3].Value)); } catch { return new Version(0, 0); }
        }

        /// The search result to the Console once per editor session (again after "Look again"): a teammate can send it.
        static void Log(Result r)
        {
            if (SessionState.GetBool(LoggedKey, false)) return;
            if (r.path == null && !r.shells) return;   // the shells are still to answer
            SessionState.SetBool(LoggedKey, true);
            FlexLog.Log(r.path != null
                ? "[live] Claude Code found: " + r.path + " (" + r.via + ")"
                : "[live] Claude Code not found on this computer. Looked at:\n  " + string.Join("\n  ", r.report));
        }

        // ── "Choose claude…" ──

        /// A file picker; the file counts once `<file> --version` says it is Claude Code. Remembered in EditorPrefs.
        public static void Choose()
        {
            var start = !string.IsNullOrEmpty(chosen) ? Path.GetDirectoryName(chosen) : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var file = EditorUtility.OpenFilePanel("Choose claude (Claude Code)", start, win ? "exe,cmd" : "");
            if (!string.IsNullOrEmpty(file)) Use(file);
        }

        /// Take this file as Claude Code if `<file> --version` says it is one (in the background; ChooseNote says how it went).
        public static void Use(string file)
        {
            if (Application.platform == RuntimePlatform.OSXEditor && file.EndsWith(".app") && File.Exists(Path.Combine(file, "Contents/MacOS/claude")))
                file = Path.Combine(file, "Contents/MacOS/claude");
            // the Claude app itself is also claude.exe on Windows: running it would open the app, not answer
            if (win && Regex.IsMatch(file, @"\\AnthropicClaude\\(app-[^\\]+\\)?claude\.exe$", RegexOptions.IgnoreCase))
            { ChooseNote = "that's the Claude app itself, not its Claude Code (look in …\\Claude\\claude-code\\<version>\\)"; LiveAgent.Recheck(); return; }
            Choosing = true; ChooseNote = "checking " + Path.GetFileName(file) + " --version…"; LiveAgent.Recheck();
            Task.Run(() => FlexSetup.Exec(file, new[] { "--version" }, 20000)).ContinueWith(t =>
            {
                var (code, output) = t.IsFaulted ? (-1, t.Exception?.GetBaseException().Message ?? "") : t.Result;
                FlexSetup.OnMain(() =>
                {
                    Choosing = false;
                    var last = (output ?? "").Trim().Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
                    if (code == 0 && output.Contains("Claude Code"))
                    {
                        chosen = file; EditorPrefs.SetString(ChosenKey, file); ChooseNote = "";
                        Again(); FlexLog.Log("[live] Claude Code chosen: " + file + " (" + last + ")");
                    }
                    else ChooseNote = "that file isn't Claude Code" + (last.Length > 0 ? ": " + last : code == -1 ? " (it didn't start)" : "");
                    LiveAgent.Recheck(); FlexSetup.Refresh();
                });
            });
        }

        /// Forget the chosen file (the search goes back to looking by itself).
        public static void Forget() { chosen = ""; EditorPrefs.DeleteKey(ChosenKey); Again(); LiveAgent.Recheck(); }
        public static string Chosen => chosen;
    }
}
