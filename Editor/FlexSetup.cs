using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    /// What FlexLab needs besides itself, as a checklist (FlexSetupPanel draws only what is missing): git, Claude Code (the one
    /// the person already has — never installed from here), signed in to Claude — required; FlexLab's tools in the person's other
    /// Claude Code and the Unity CLI + com.unity.pipeline — optional. Each row knows its state and has one button; the Unity CLI
    /// installer streams its output into its row line by line. Mac and Windows.
    [InitializeOnLoad]
    public static class FlexSetup
    {
        public const string PipelinePackage = "com.unity.pipeline", PipelineVersion = "1.0.0";
        public static event Action Changed;
        public static string Note { get; private set; } = "";
        static bool win => Application.platform == RuntimePlatform.WindowsEditor;
        static readonly string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        /// For tests: pretend these are missing ("git,claude,login,unity"); also the FLEXLAB_SETUP_FAKE variable.
        public static string FakeMissing { get => fake ?? Environment.GetEnvironmentVariable("FLEXLAB_SETUP_FAKE") ?? ""; set { fake = value; Changed?.Invoke(); } }
        static string fake;
        static bool Fake(string what) => FakeMissing.Split(',').Select(s => s.Trim()).Contains(what);

        static FlexSetup()
        {
            if (Application.isBatchMode) return;
            EditorApplication.update += Tick;
            FlexConnect.Changed += () => Changed?.Invoke();
            Refresh();
        }

        // ── Unity CLI + com.unity.pipeline (optional) ──

        public static bool HasPipeline
        {
            get
            {
                if (Directory.Exists(Path.Combine("Packages", PipelinePackage))) return true;
                try { return File.ReadAllText(Path.Combine("Packages", "manifest.json")).Contains("\"" + PipelinePackage + "\""); } catch { return true; }
            }
        }
        /// An older com.unity.pipeline (0.x): FlexLab's CLI commands need 1.0.0+ (they are left out below it, the project still compiles).
        public static bool OldPipeline
        {
            get
            {
                try
                {
                    var v = (string)Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine("Packages", "manifest.json")))["dependencies"]?[PipelinePackage];
                    return v != null && Regex.IsMatch(v, @"^0\.");
                }
                catch { return false; }
            }
        }
        /// For tests: the HOME the Unity CLI installer runs with while FLEXLAB_SETUP_FAKE has "unity" (this computer's own
        /// ~/.unity and Unity Hub settings stay untouched); without it the test refuses to run the real installer.
        static string TestHome => Environment.GetEnvironmentVariable("FLEXLAB_TEST_HOME") ?? "";
        static string WinLocal(string h) => Path.Combine(h, "AppData", "Local");

        /// Where Unity's installer puts the CLI: ~/.unity/bin on a Mac, %LOCALAPPDATA%\Unity\bin on Windows, or $UNITY_CLI_HOME/bin.
        /// The installer adds it to PATH for new terminals only: Unity's own PATH doesn't have it until Unity restarts.
        static IEnumerable<string> CliDirs()
        {
            var cliHome = Environment.GetEnvironmentVariable("UNITY_CLI_HOME");
            if (!string.IsNullOrEmpty(cliHome)) yield return Path.Combine(cliHome, "bin");
            if (Fake("unity"))
            {   // the test sees only what its own installer run puts in its HOME
                if (TestHome.Length > 0) { yield return Path.Combine(TestHome, ".unity", "bin"); yield return Path.Combine(WinLocal(TestHome), "Unity", "bin"); }
                yield break;
            }
            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)) yield return d;
            if (win)
            {
                yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "bin");
                foreach (var t in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
                {
                    string p = null; try { p = Environment.GetEnvironmentVariable("Path", t); } catch { }
                    foreach (var d in (p ?? "").Split(';')) yield return Environment.ExpandEnvironmentVariables(d.Trim());
                }
            }
            yield return Path.Combine(home, ".unity", "bin"); yield return Path.Combine(home, ".local", "bin");
            if (!win) { yield return "/usr/local/bin"; yield return "/opt/homebrew/bin"; }
        }
        public static string UnityCli
        {
            get
            {
                foreach (var d in CliDirs())
                {
                    if (string.IsNullOrWhiteSpace(d)) continue;
                    try { var p = Path.Combine(d.Trim('"'), win ? "unity.exe" : "unity"); if (File.Exists(p)) return p; } catch { }
                }
                return null;
            }
        }
        public static bool HasClaude => !string.IsNullOrEmpty(LiveAgent.ClaudePath);   // a test's "claude" is handled by ClaudeFind (a chosen file still counts)

        /// "Unity CLI, com.unity.pipeline" — what can be installed with one click and is missing.
        public static List<string> Missing()
        {
            var l = new List<string>();
            if (UnityCli == null) l.Add("Unity CLI");
            if (!HasPipeline) l.Add(PipelinePackage);
            else if (OldPipeline) l.Add(PipelinePackage + " " + PipelineVersion + " (yours is older)");
            return l;
        }
        public static bool Busy => rows.Values.Any(r => r.busy);
        /// The Unity CLI part, checked every few seconds (for windows that draw often); Claude Code too.
        public static List<string> Now { get; private set; } = new();
        public static bool ClaudeMissing { get; private set; }

        // ── git ──

        /// git that works: on a Mac /usr/bin/git only once the Command Line Tools are there (otherwise it opens Apple's dialog).
        public static string GitExe { get; private set; }
        /// git to run: the one found (Unity's own PATH can be older than the install, or miss Homebrew), else "git" from PATH.
        public static string Git => GitExe ?? "git";
        static string FindGit()
        {
            if (Fake("git")) return null;
            var names = win ? new[] { "git.exe" } : new[] { "git" };
            var dirs = ((Environment.GetEnvironmentVariable("PATH") ?? "") + Path.PathSeparator + (win ? ShellPath() : "")).Split(Path.PathSeparator).Where(d => d.Length > 0 && (win || d != "/usr/bin"))
                .Concat(win ? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd") }
                            : new[] { "/opt/homebrew/bin", "/usr/local/bin" });
            foreach (var d in dirs) foreach (var n in names) { try { var p = Path.Combine(d.Trim('"'), n); if (File.Exists(p)) return p; } catch { } }
            if (win)
            {   // the git that comes inside GitHub Desktop, Fork or SourceTree (Unity may not see it on PATH)
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var inside = new List<string>();
                try { if (Directory.Exists(Path.Combine(local, "GitHubDesktop"))) inside.AddRange(Directory.GetDirectories(Path.Combine(local, "GitHubDesktop"), "app-*").OrderByDescending(x => x).Select(x => Path.Combine(x, "resources", "app", "git", "cmd", "git.exe"))); } catch { }
                inside.Add(Path.Combine(local, "Fork", "gitInstance")); inside.Add(Path.Combine(local, "Atlassian", "SourceTree", "git_local", "bin", "git.exe"));
                foreach (var f in inside)
                {
                    try
                    {
                        if (File.Exists(f)) return f;
                        if (Directory.Exists(f)) { var g = Directory.GetFiles(f, "git.exe", SearchOption.AllDirectories).FirstOrDefault(x => x.Replace('\\', '/').Contains("/cmd/")); if (g != null) return g; }
                    }
                    catch { }
                }
            }
            if (!win && File.Exists("/usr/bin/git") && Exec("/usr/bin/xcode-select", new[] { "-p" }, 5000).code == 0) return "/usr/bin/git";
            return null;
        }

        // ── the rows ──

        public class Row
        {
            public string id, title, what, detail = "", command, link;
            public bool required, ok, busy, failed;
            public bool? known;   // null: still checking
            public readonly List<string> lines = new();
            public string button; public Action click;
            /// a second, smaller action under the text ("Choose claude…"), a note under it, and a fold of details ("where FlexLab looked")
            public string button2, note2, foldTitle, foldCopy; public Action click2; public List<string> foldLines;
            public bool foldOpen;
        }
        static readonly Dictionary<string, Row> rows = new();
        static Row R(string id) => rows.TryGetValue(id, out var r) ? r : rows[id] = new Row { id = id };
        static readonly ConcurrentQueue<Action> main = new();
        internal static void OnMain(Action a) => main.Enqueue(a);

        static bool? signedIn; static string signedWhy = "";
        static Task loginProbe, gitProbe;
        static double pollUntil, pollNext, checkedAt;
        static string pollWhat;

        /// Check everything again (in the background).
        public static void Refresh()
        {
            LiveAgent.Recheck();
            gitProbe ??= Task.Run(() => { var g = FindGit(); OnMain(() => { GitExe = g; gitProbe = null; Changed?.Invoke(); }); });
            ProbeLogin();
        }

        public static IEnumerable<Row> Rows()
        {
            // git is already there for everyone (Unity downloaded FlexLab with it): nothing to install here, only where it is
            var git = R("git"); git.title = "git"; git.required = false; git.known = gitProbe == null ? true : (bool?)null; git.ok = GitExe != null;
            git.what = "FlexLab saves your work with it (commits).";
            git.button = null; git.command = null;
            git.detail = git.ok ? GitExe : "not found by FlexLab — commits from FlexLab won't work until it is on PATH (restart Unity after installing a git client).";
            yield return git;

            // Claude Code is never installed from here: teammates already have it (VS Code, the Claude app or a terminal)
            var cc = R("claude"); cc.title = "Claude Code"; cc.required = true; cc.known = true; cc.ok = HasClaude;
            cc.what = "FlexLab AI uses the Claude Code you already have (VS Code, the Claude app or a terminal) — open it once and sign in.";
            if (!cc.ok)
            {   // the main row stays short: what's wrong, one sentence, Look again, Choose claude…; the details are folded
                cc.title = "Claude Code not connected";
                cc.what = "Copy the prompt and paste it into your Claude Code (VS Code, the Claude app or a terminal): it connects itself.";
            }
            cc.detail = cc.ok ? LiveAgent.ClaudePath : ClaudeFind.Searching ? "looking in your shell…" : "";
            cc.button = cc.ok ? null : "Copy the prompt"; cc.click = () => EditorGUIUtility.systemCopyBuffer = ClaudeFind.ConnectPrompt;
            // or FlexLab looks once more, and the person can see (and send) where it looked
            cc.button2 = cc.ok ? null : "Look again"; cc.click2 = () => { LiveAgent.LookAgain(); Refresh(); };
            cc.note2 = cc.ok ? null : ClaudeFind.ChooseNote;
            cc.foldLines = cc.ok ? null : ClaudeFind.Places; cc.foldTitle = "Where FlexLab looked"; cc.foldCopy = ClaudeFind.Report;
            yield return cc;

            var li = R("login"); li.title = "Signed in to Claude"; li.required = true; li.what = "Claude Code needs your Claude account (Pro, Max, Team or Enterprise).";
            li.known = cc.ok ? signedIn.HasValue : false; li.ok = cc.ok && signedIn == true;
            li.detail = signedIn == null ? "checking…" : signedWhy;
            li.button = cc.ok && signedIn == false ? (pollWhat == "login" ? "Waiting…" : "Sign in") : null;
            // a terminal with the Claude Code found above: it shows Anthropic's sign-in; FlexLab looks again every few seconds
            li.click = () => { OpenTerminal("login", Q(LiveAgent.ClaudePath) + " auth login", Q(LiveAgent.ClaudePath) + " auth login"); Poll("login"); };
            li.busy = pollWhat == "login";
            yield return li;

            var mc = R("connect"); mc.title = "Use Unity from your other agents"; mc.required = false; mc.known = true;
            mc.what = "Not needed for FlexLab AI. Lets Claude Code (VS Code, a terminal), Claude Desktop's chat, Cursor or Codex run checks in this project's Unity too.";
            mc.ok = FlexConnect.Connected; mc.busy = FlexConnect.Busy;
            var clients = FlexClients.All();
            var agents = "Claude Code " + (mc.ok && cc.ok ? "✓" : cc.ok ? "off" : "—") + " · " + FlexClients.Summary();
            mc.detail = (FlexConnect.Note.Length > 0 ? FlexConnect.Note + "\n" : "") + agents;
            mc.button = !cc.ok && !clients.Any(c => c.Installed) ? null : mc.ok ? "Disconnect" : "Connect";
            mc.click = mc.ok ? FlexConnect.Disconnect : FlexConnect.Connect;
            // connected by itself (Claude Code only): the other installed agents join with one more button
            var missing = clients.Where(c => c.Installed && !c.Has).Select(c => c.title).ToList();
            if (mc.ok && missing.Count > 0) { mc.button2 = "Add " + string.Join(", ", missing); mc.click2 = () => FlexConnect.Connect(true); }
            else if (mc.ok && clients.Any(c => c.Has))
            {   // a short tool list per agent: two tools instead of all of them, for agents with a small context
                mc.button2 = "Tool lists…";
                mc.click2 = () =>
                {
                    var menu = new GenericMenu();
                    foreach (var c in FlexClients.All().Where(c => c.Has))
                    {
                        var id = c.id; bool on = FlexClients.IsCompact(id);
                        menu.AddItem(new GUIContent(c.title + ": short list (2 tools, for a small context)"), on, () => { FlexClients.SetCompact(id, !on); Refresh(); });
                    }
                    menu.ShowAsContext();
                };
            }
            yield return mc;

            var uc = R("unity"); uc.title = "Unity CLI + com.unity.pipeline"; uc.required = false; uc.known = true;
            uc.what = "Lets the agent change the open scene through Unity's own command line.";
            var m = Missing(); uc.ok = m.Count == 0 && adding == null;
            uc.detail = uc.busy ? Note : uc.ok ? "installed" : (Note.Length > 0 ? Note : "missing: " + string.Join(", ", m));
            uc.button = uc.ok || uc.busy ? null : uc.failed ? "Try again" : "Install"; uc.click = InstallUnityCli;
            // when it fails: what to run by hand (Copy) — the installer in a terminal, or the package line for Packages/manifest.json
            uc.command = UnityCli == null ? CliCommand : "\"" + PipelinePackage + "\": \"" + PipelineVersion + "\"";
            yield return uc;
        }

        /// Something required is missing (the FlexLab window shows the checklist).
        public static bool NeedsSetup => Rows().Any(r => r.required && r.known == true && !r.ok) || rows.Values.Any(r => r.busy && r.required);
        /// The one Install button: git is the only required thing FlexLab can start installing (Claude Code is never installed from here).

        static void Tick()
        {
            while (main.TryDequeue(out var a)) try { a(); } catch (Exception e) { FlexLog.LogException(e); }
            WatchAdd();
            var now = EditorApplication.timeSinceStartup;
            if (now - checkedAt > 5)
            {
                checkedAt = now;
                if (!HasClaude && !R("claude").busy) LiveAgent.Recheck();   // opened or installed meanwhile?
                var m = Missing(); var c = !HasClaude;
                if (string.Join(",", m) != string.Join(",", Now) || c != ClaudeMissing) { Now = m; ClaudeMissing = c; if (!c) ProbeLogin(); Changed?.Invoke(); }
            }
            // after "Sign in" or "Install git": check every few seconds for up to 3 minutes
            if (pollWhat != null && now > pollNext)
            {
                pollNext = now + 4;
                if (now > pollUntil) { pollWhat = null; Changed?.Invoke(); }
                else if (pollWhat == "login") { if (signedIn == true) { pollWhat = null; Changed?.Invoke(); } else ProbeLogin(); }
                else if (pollWhat == "git") { if (GitExe != null) { pollWhat = null; Changed?.Invoke(); } else Refresh(); }
            }
        }
        static void Poll(string what) { pollWhat = what; pollUntil = EditorApplication.timeSinceStartup + 180; pollNext = EditorApplication.timeSinceStartup + 4; Changed?.Invoke(); }

        // ── signed in: `claude auth status` (JSON, "loggedIn"); older Claude Code without it: a one-turn --print ──

        static void ProbeLogin()
        {
            if (loginProbe != null || !HasClaude) return;
            if (Fake("login")) { signedIn = false; signedWhy = "not signed in"; return; }
            var claude = LiveAgent.ClaudePath;
            loginProbe = Task.Run(() =>
            {
                var (code, o) = Exec(claude, new[] { "auth", "status" }, 20000);
                bool? ok = null; string why;
                var m = Regex.Match(o, "\"loggedIn\"\\s*:\\s*(true|false)");
                if (m.Success)
                {
                    ok = m.Groups[1].Value == "true";
                    var method = Regex.Match(o, "\"authMethod\"\\s*:\\s*\"([^\"]*)\"").Groups[1].Value;
                    why = ok == true ? "signed in" + (method.Length > 0 ? " (" + method + ")" : "") : "not signed in";
                }
                else
                {
                    var (c2, o2) = Exec(claude, new[] { "--print", "--max-turns", "1", "--model", "haiku", "Reply with the word OK." }, 90000);
                    if (c2 == 0) { ok = true; why = "signed in"; }
                    else if (Regex.IsMatch(o2, @"/login|not logged in|log in|Invalid API key|OAuth|authenticat", RegexOptions.IgnoreCase)) { ok = false; why = "not signed in"; }
                    else why = "couldn't check: " + LastLine(o2);
                }
                OnMain(() => { signedIn = ok; signedWhy = why; loginProbe = null; Changed?.Invoke(); });
            });
        }
        public static bool? SignedIn => Fake("login") ? false : signedIn;
        public static string SignedInWhy => signedWhy;

        // ── installing ──

        /// Run a process and show its output in the row line by line (the last few lines); done(true) on exit code 0.
        public static void Stream(Row row, ProcessStartInfo psi, Action<bool> done)
        {
            row.busy = true; row.failed = false; row.lines.Clear(); Changed?.Invoke();
            Prepare(psi);
            Task.Run(() =>
            {
                int code = -1;
                try
                {
                    using var p = new Process { StartInfo = psi };
                    void Add(string l) { if (string.IsNullOrWhiteSpace(l)) return; l = Regex.Replace(l, @"\x1B\[[0-9;?]*[A-Za-z]", "").Trim(); OnMain(() => { row.lines.Add(l); if (row.lines.Count > 200) row.lines.RemoveAt(0); Changed?.Invoke(); }); }
                    p.OutputDataReceived += (_, e) => Add(e.Data); p.ErrorDataReceived += (_, e) => Add(e.Data);
                    p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine();
                    if (!p.WaitForExit(600000)) { try { p.Kill(); } catch { } Add("didn't finish in 10 minutes"); }
                    else { p.WaitForExit(); code = p.ExitCode; }
                }
                catch (Exception e) { OnMain(() => row.lines.Add(e.Message)); }
                OnMain(() => { row.busy = false; row.failed = code != 0; try { done?.Invoke(code == 0); } catch (Exception e) { FlexLog.LogException(e); } Changed?.Invoke(); });
            });
        }

        /// The command a person can run themselves when the one-click install fails (Copy in the row).
        public static string CliCommand => win ? "irm https://unity.com/install.ps1 | iex" : "curl -fsSL https://unity.com/install.sh | bash";
        static AddRequest adding;
        public static bool AddingPipeline => adding != null;

        /// The Unity CLI with Unity's own installer (its output streams into the row), then com.unity.pipeline through Package
        /// Manager. The package goes last: adding it reloads scripts, which would cut off the installer's output mid-way.
        /// Done = the CLI is really there and the package is in the manifest; otherwise the row says why and offers the command.
        public static void InstallUnityCli()
        {
            var row = R("unity");
            if (row.busy || adding != null) return;
            row.failed = false; row.lines.Clear(); Note = "";
            if (UnityCli != null) { AddPipeline(row); Changed?.Invoke(); return; }
            if (Fake("unity") && TestHome.Length == 0) { Note = "test: set FLEXLAB_TEST_HOME to a temp folder to run the real installer"; row.failed = true; Changed?.Invoke(); return; }
            Note = "installing the Unity CLI…";
            // PowerShell 5 may still default to old TLS: ask for TLS 1.2; `iex` hides the installer's exit code, so success is
            // judged by the CLI being there. bash: pipefail, so a failed download is a failure, not an empty script run.
            var psi = win
                ? new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"$ProgressPreference='SilentlyContinue'; [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; irm https://unity.com/install.ps1 | iex\"")
                : new ProcessStartInfo("/bin/bash", "-c \"set -o pipefail; curl -fsSL https://unity.com/install.sh | bash\"");
            psi.EnvironmentVariables["NO_COLOR"] = "1";
            if (Fake("unity"))
            {   // the test's own HOME: the real ~/.unity, shell files and Unity Hub settings are never touched
                psi.EnvironmentVariables["HOME"] = TestHome; psi.EnvironmentVariables.Remove("ZDOTDIR");
                if (win) { psi.EnvironmentVariables["USERPROFILE"] = TestHome; psi.EnvironmentVariables["LOCALAPPDATA"] = WinLocal(TestHome); psi.EnvironmentVariables["APPDATA"] = Path.Combine(TestHome, "AppData", "Roaming"); }
            }
            Stream(row, psi, ok =>
            {
                var cli = UnityCli;
                if (cli != null) { row.failed = false; Note = "Unity CLI installed: " + cli; FlexLog.Log("[flexlab] " + Note); AddPipeline(row); return; }
                row.failed = true;
                var last = row.lines.LastOrDefault(l => Regex.IsMatch(l, "error|fail|denied|could not|cannot|unable", RegexOptions.IgnoreCase)) ?? row.lines.LastOrDefault() ?? "no output";
                Note = ok ? "the installer finished, but there's no unity in " + string.Join(" or ", CliDirs().Take(2)) + " — " + last : "the Unity CLI didn't install: " + last;
                FlexLog.LogWarning("[flexlab] " + Note + "\n" + string.Join("\n", row.lines));
            });
            Changed?.Invoke();
        }

        static void AddPipeline(Row row)
        {
            if (HasPipeline && !OldPipeline) return;
            Note = (HasPipeline ? "updating " : "adding ") + PipelinePackage + " " + PipelineVersion + "…";
            row.lines.Add(Note); row.busy = true;
            adding = Client.Add(PipelinePackage + "@" + PipelineVersion);
        }

        /// Package Manager's answer: a failure stays in the row (a success reloads scripts and the row turns green).
        static void WatchAdd()
        {
            if (adding == null || !adding.IsCompleted) return;
            var row = R("unity"); row.busy = false;
            if (adding.Status == StatusCode.Failure)
            {
                row.failed = true; Note = "couldn't add " + PipelinePackage + ": " + (adding.Error?.message ?? "Package Manager failed");
                row.lines.Add(Note); FlexLog.LogWarning("[flexlab] " + Note);
            }
            else Note = PipelinePackage + " " + adding.Result?.version + " added";
            adding = null; Changed?.Invoke();
        }
        /// Kept for older callers: the Unity CLI part.
        public static void Install() => InstallUnityCli();

        // ── processes ──

        /// PATH for the tools (Unity started from the Hub/Finder has a short PATH): LiveAgent's own, so both see the same programs.
        public static string ShellPath() => LiveAgent.ShellPath();

        static void Prepare(ProcessStartInfo psi)
        {
            psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true; psi.RedirectStandardInput = false;
            psi.WorkingDirectory = Path.GetFullPath(".");
            psi.EnvironmentVariables["PATH"] = ShellPath();
            // Claude Code on the subscription only, as FlexLab AI runs it (LiveAgent.SubscriptionOnly)
            foreach (var name in NotPassed) psi.EnvironmentVariables.Remove(name);
        }
        /// Variables that would send Claude Code to a paid API key or another provider instead of the person's subscription.
        static readonly string[] NotPassed = { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY" };

        /// Run a program in the project folder and wait: (exit code, stdout+stderr). -1 when it couldn't start or timed out.
        public static (int code, string output) Exec(string file, string[] args, int timeoutMs, string cwd = null, Dictionary<string, string> env = null)
        {
            try
            {
                var line = string.Join(" ", args.Select(Q));
                // a .cmd (npm's claude.cmd) runs through cmd.exe, as the agent itself starts it
                var psi = win && (file.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                    ? new ProcessStartInfo("cmd.exe", "/c \"" + Q(file) + " " + line + "\"") : new ProcessStartInfo(file, line);
                Prepare(psi);
                if (cwd != null) psi.WorkingDirectory = cwd;
                if (env != null) foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;
                using var p = Process.Start(psi);
                var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return (-1, "timed out"); }
                p.WaitForExit();
                return (p.ExitCode, o.Result + e.Result);
            }
            catch (Exception ex) { return (-1, ex.Message); }
        }

        /// Open a real terminal window in the project folder running these commands (sign-ins and installs that ask questions).
        public static void OpenTerminal(string name, string mac, string windows)
        {
            try
            {
                var dir = Path.GetFullPath(Path.Combine("Library", "FlexLabLive"));
                Directory.CreateDirectory(dir);
                var proj = Path.GetFullPath(".");
                if (win)
                {
                    var f = Path.Combine(dir, "setup-" + name + ".cmd");
                    // UTF-8 for non-Latin folder names; no API key variables (FlexLab runs Claude Code on the subscription only, the
                    // sign-in must too); the same PATH FlexLab uses
                    File.WriteAllText(f, "@echo off\r\nchcp 65001 >nul\r\n" + string.Concat(NotPassed.Select(v => "set " + v + "=\r\n")) +
                        "set \"PATH=" + ShellPath() + "\"\r\ncd /d \"" + proj + "\"\r\n" + windows + "\r\n", new System.Text.UTF8Encoding(false));
                    Process.Start(new ProcessStartInfo("cmd.exe", "/c start \"FlexLab\" cmd /k \"\"" + f + "\"\"") { UseShellExecute = false, CreateNoWindow = true });
                }
                else
                {
                    var f = Path.Combine(dir, "setup-" + name + ".command");
                    File.WriteAllText(f, "#!/bin/bash\ncd " + Q(proj) + "\nexport PATH=" + Q(ShellPath()) + "\nunset " + string.Join(" ", NotPassed) + "\n" + mac + "\n");
                    Exec("/bin/chmod", new[] { "755", f }, 5000);
                    if (Application.platform == RuntimePlatform.LinuxEditor)
                    {   // the desktop's own terminal (Debian/Ubuntu's alternative first), else the common ones
                        var term = new[] { "x-terminal-emulator", "gnome-terminal", "konsole", "xfce4-terminal", "xterm" }
                            .Select(n => WhereOnPath(n)).FirstOrDefault(p => p != null) ?? throw new Exception("no terminal program found (x-terminal-emulator, gnome-terminal, konsole, xterm)");
                        Process.Start(new ProcessStartInfo(term, (Path.GetFileName(term) == "gnome-terminal" ? "-- " : "-e ") + "/bin/bash " + Q(f)) { UseShellExecute = false });
                    }
                    else Process.Start(new ProcessStartInfo("/usr/bin/open", "-a Terminal " + Q(f)) { UseShellExecute = false });
                }
            }
            catch (Exception e) { FlexLog.LogWarning("[flexlab] couldn't open a terminal: " + e.Message); }
        }

        static string WhereOnPath(string exe)
        {
            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Concat(new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps") }))
            { try { var p = Path.Combine(d.Trim('"'), exe); if (File.Exists(p)) return p; } catch { } }
            return null;
        }
        public static string Q(string a) => win ? (a.Length > 0 && !a.Any(ch => ch == ' ' || ch == '"') ? a : "\"" + a.Replace("\"", "\\\"") + "\"")
                                                : (Regex.IsMatch(a, @"^[\w@%+=:,./-]+$") ? a : "'" + a.Replace("'", "'\\''") + "'");
        static string LastLine(string s) => (s ?? "").Trim().Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";

        // ── for SelfCheck: one line each, pass or fail (blocking: run it off the main thread) ──

        public static List<(bool ok, string text)> CheckLines()
        {
            var l = new List<(bool, string)>();
            var claude = LiveAgent.ClaudePath;
            if (claude.Length == 0) claude = ClaudeFind.Search(true).path ?? "";   // the shells too (this runs off the main thread)
            if (claude.Length == 0) l.Add((false, "Claude Code: not found on this computer (FlexLab window: Look again, or Choose claude…)"));
            else
            {
                var (c, v) = Exec(claude, new[] { "--version" }, 20000);
                l.Add((c == 0, "Claude Code " + (c == 0 ? LastLine(v) : "found but doesn't start: " + LastLine(v)) + " — " + claude));
                var (c2, o2) = Exec(claude, new[] { "auth", "status" }, 20000);
                var m = Regex.Match(o2, "\"loggedIn\"\\s*:\\s*(true|false)");
                l.Add(m.Success ? (m.Groups[1].Value == "true", m.Groups[1].Value == "true" ? "signed in to Claude" : "not signed in to Claude (FlexLab window → Sign in)")
                                : (false, "signed in to Claude: couldn't tell (" + LastLine(o2) + ")"));
            }
            var url = FlexConnect.Url;
            if (url == null) l.Add((false, "FlexLab tools (MCP): the server isn't running"));
            else
            {
                try
                {
                    using var h = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                    var body = new System.Net.Http.StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\"}}", Encoding.UTF8, "application/json");
                    var r = h.PostAsync(url, body).Result; var t = r.Content.ReadAsStringAsync().Result;
                    l.Add((r.IsSuccessStatusCode && t.Contains("\"flexlab\""), $"FlexLab tools (MCP) answer on port {FlexConnect.Port}" + (r.IsSuccessStatusCode ? "" : ": HTTP " + (int)r.StatusCode)));
                }
                catch (Exception e) { l.Add((false, $"FlexLab tools (MCP) on port {FlexConnect.Port}: no answer ({e.GetBaseException().Message})")); }
            }
            if (FlexConnect.Connected) { var (ok, why) = FlexConnect.Registered(); l.Add((ok, "FlexLab tools in your other Claude Code: " + why)); }
            return l;
        }
    }
}
