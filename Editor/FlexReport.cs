using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using static FlexLab.Live.FlexUI;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    /// Errors and feedback go to the FlexLab team as GitHub issues in the FlexLab repository, which is PUBLIC. So only FlexLab's own
    /// errors go (its code in the stack, its "[live]" lines, FlexLab AI failures) — never the game's own errors — and without the
    /// project's name, the person's name or file paths: home folders become "~", the project's files "Assets/…". Collected (the same
    /// one is counted, not repeated) and sent every 10 minutes into ONE issue per editor per day (as comments), marked with an
    /// anonymous id. Not sent yet — kept on disk and sent later.
    [InitializeOnLoad]
    public static class FlexReport
    {
        public static bool Enabled { get => EditorPrefs.GetBool("FlexLab.Live.Reports", true); set => EditorPrefs.SetBool("FlexLab.Live.Reports", value); }
        public static string Repo => EditorPrefs.GetString("FlexLab.Live.ReportRepo", "mramirmukhtar/FlexLab");
        public static string Status { get; private set; } = "";
        public static event Action Changed;

        [Serializable] class Entry { public string key, kind, text, stack, first, last; public int count; }
        [Serializable] class Store { public List<Entry> pending = new(); public string issueDay; public int issue; }
        static readonly string Dir = Path.Combine("Library", "FlexLabLive", "reports");
        static string FilePath => Path.Combine(Dir, "pending.json");
        static readonly object gate = new();
        static Store store; static Task<string> sending;
        static readonly System.Collections.Concurrent.ConcurrentQueue<Entry> incoming = new();

        static FlexReport()
        {
            Application.logMessageReceivedThreaded += OnLog;   // any thread: only queue here
            EditorApplication.update += Tick;
        }
        // kept across script reloads (otherwise every compile would send a minute later)
        static double nextSend { get => SessionState.GetFloat("FlexLab.Live.ReportNext", 60); set => SessionState.SetFloat("FlexLab.Live.ReportNext", (float)value); }
        static double savedAt; static bool unsaved;

        public static int PendingCount { get { Load(); lock (gate) return store.pending.Count; } }

        static void OnLog(string text, string stack, LogType type)
        {
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
            if (text != null && text.StartsWith("[flexlab-report]")) return;   // our own messages
            if (!Ours(text, stack)) return;   // the game's own errors are the team's business, not FlexLab's — they never leave
            incoming.Enqueue(new Entry { kind = type.ToString(), text = Short(text, 600), stack = Short(stack, 1500) });   // cleaned on the main thread (Tick)
        }

        /// A FlexLab AI failure (Claude Code error, stopped, didn't answer).
        public static void Agent(string text) => incoming.Enqueue(new Entry { kind = "FlexLab AI", text = Short(text, 600), stack = "" });

        /// A FlexLab error: its own "[live]" line, or FlexLab's code is the first frame past Unity and .NET.
        /// Not FlexLab's: a compile error in the game's code that Hot passes on, an exception thrown in the game's code
        /// (even when FlexLab or the agent called it).
        static bool Ours(string text, string stack)
        {
            text ??= "";
            if (text.StartsWith("[hot]") && text.Contains(": error CS")) return false;
            if (text.Contains("[live]")) return true;
            foreach (var l in (stack ?? "").Split('\n'))
            {
                var s = l.Trim();
                if (s.Length == 0 || s.StartsWith("UnityEngine.") || s.StartsWith("UnityEditor.") || s.StartsWith("System.")) continue;
                return s.Contains("FlexLab.Live") || s.Contains("com.flexlab.live");
            }
            return false;
        }

        static readonly System.Text.RegularExpressions.Regex HomeRx = new(@"(/Users/|/home/|[A-Za-z]:[\\/]Users[\\/])[^/\\\s""']+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        static readonly System.Text.RegularExpressions.Regex AssetsRx = new(@"\bAssets[\\/][^\s""':,()\]\[]+");
        /// No names or the game's file paths in a public issue: home folders → "~", the project's files → "Assets/…".
        public static string Scrub(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (home.Length > 1) s = s.Replace(home, "~").Replace(home.Replace('\\', '/'), "~");
            s = HomeRx.Replace(s, "~");
            s = AssetsRx.Replace(s, "Assets/…");
            var user = Environment.UserName; if (user.Length > 2) s = s.Replace(user, "~user");
            var name = LiveSession.Name; if (!string.IsNullOrEmpty(name) && name.Length > 2) s = s.Replace(name, "~user");
            var project = Application.productName; if (!string.IsNullOrEmpty(project) && project.Length > 2) s = s.Replace(project, "~project");
            return s;
        }

        /// The same short id for the same person and project every day, which tells nobody who or which game it is.
        static string AnonId()
        {
            using var h = System.Security.Cryptography.SHA256.Create();
            var b = h.ComputeHash(Encoding.UTF8.GetBytes(Environment.UserName + "|" + SystemInfo.deviceUniqueIdentifier + "|" + Path.GetFullPath(".")));
            return BitConverter.ToString(b, 0, 4).Replace("-", "").ToLowerInvariant();
        }

        static void Tick()
        {
            if (!incoming.IsEmpty)
            {
                Load();
                lock (gate)
                    while (incoming.TryDequeue(out var e))
                    {
                        e.text = Scrub(e.text); e.stack = Scrub(e.stack);
                        e.key = e.kind + "|" + e.text + "|" + FirstLines(e.stack, 3);
                        var now = DateTime.Now.ToString("HH:mm:ss");
                        var have = store.pending.FirstOrDefault(x => x.key == e.key);
                        if (have != null) { have.count++; have.last = now; }
                        else if (store.pending.Count < 300) { e.count = 1; e.first = e.last = now; store.pending.Add(e); }
                    }
                unsaved = true;
            }
            if (unsaved && EditorApplication.timeSinceStartup - savedAt > 5) { unsaved = false; savedAt = EditorApplication.timeSinceStartup; Save(); }   // not every frame
            if (sending != null && sending.IsCompleted)
            {
                Status = sending.IsFaulted ? "couldn't send: " + sending.Exception?.InnerException?.Message : sending.Result;
                sending = null; Changed?.Invoke();
            }
            if (Enabled && sending == null && EditorApplication.timeSinceStartup > nextSend)
            {
                nextSend = EditorApplication.timeSinceStartup + 600;
                if (PendingCount > 0) SendErrors();
            }
        }

        /// Send the collected errors now (one issue per person per day, comments after that).
        public static void SendErrors()
        {
            if (sending != null) return;
            Load();
            // what an older FlexLab kept (the game's errors too) never goes: only FlexLab's own, cleaned
            lock (gate) store.pending.RemoveAll(x => x.kind != "FlexLab AI" && !Ours(x.text, x.stack));
            List<Entry> batch; Dictionary<string, int> counts; lock (gate) { batch = store.pending.ToList(); counts = batch.ToDictionary(x => x.key, x => x.count); }
            if (batch.Count == 0) return;
            var head = Header(); var day = DateTime.Now.ToString("yyyy-MM-dd");
            int issue; string issueDay; lock (gate) { issue = store.issue; issueDay = store.issueDay; }
            var body = new StringBuilder(head).Append("\n\n");
            var sent = new HashSet<string>();
            foreach (var e in batch.OrderByDescending(x => counts[x.key]))
            {
                if (body.Length > 55000) break;   // GitHub takes up to 65536 characters; the rest goes next time
                sent.Add(e.key);
                body.Append($"**{e.kind}** ×{counts[e.key]} ({e.first}–{e.last})\n```\n{Scrub(e.text)}\n");
                if (!string.IsNullOrWhiteSpace(e.stack)) body.Append(FirstLines(Scrub(e.stack), 8)).Append('\n');
                body.Append("```\n");
            }
            var gh = Gh(); var repo = Repo; var cwd = Path.GetFullPath(".");
            Status = "sending errors…"; Changed?.Invoke();
            sending = Task.Run(() =>
            {
                if (gh == null && Token.Length == 0) return "not sent yet — kept, will try again";
                if (issue > 0 && issueDay == day)
                {
                    var err = Comment(gh, cwd, repo, issue, body.ToString());
                    if (err != null) return "not sent yet: " + err + " — kept, will try again";
                }
                else
                {
                    var (num, err) = NewIssue(gh, cwd, repo, $"[FlexLab errors] {AnonId()} · {day}", body.ToString());
                    if (err != null) return "not sent yet: " + err + " — kept, will try again";
                    issue = num;
                    lock (gate) { store.issue = issue; store.issueDay = day; }
                }
                lock (gate)
                {
                    foreach (var x in store.pending) if (sent.Contains(x.key)) x.count -= counts[x.key];   // what came in meanwhile stays
                    store.pending.RemoveAll(x => sent.Contains(x.key) && x.count <= 0);
                }
                Save();
                return $"errors sent to the FlexLab team ({sent.Count}) · issue #{issue}";
            });
        }

        /// Feedback from the small window: a new issue with the text and, if asked, the recent errors.
        public static Task<string> SendFeedback(string text, bool withErrors, IList<string> files = null)
        {
            Load();
            var gh = Gh(); var repo = Repo; var cwd = Path.GetFullPath("."); var who = LiveSession.Name;
            var body = new StringBuilder(text.Trim());
            if (files != null && files.Count > 0) body.Append("\n\n**Attached** (added below by the sender): ").Append(string.Join(", ", files.Select(Path.GetFileName)));
            body.Append("\n\n---\n").Append(Header());
            if (withErrors)
                lock (gate)
                    foreach (var e in store.pending.OrderByDescending(x => x.count).Take(15))
                        body.Append($"\n**{e.kind}** ×{e.count}\n```\n{Scrub(e.text)}\n{FirstLines(Scrub(e.stack), 5)}\n```");
            var title = "[FlexLab feedback] " + Clean(Short(text.Trim().Split('\n')[0], 70)) + " · " + AnonId();
            return Task.Run(() =>
            {
                var (num, err) = NewIssue(gh, cwd, repo, title, body.ToString());
                if (err == null) return $"sent — thank you! (#{num})";
                Directory.CreateDirectory(Dir); File.WriteAllText(Path.Combine(Dir, $"feedback-{DateTime.Now:yyyyMMdd-HHmmss}.md"), title + "\n\n" + body);
                return "saved, not sent yet (" + err + ") — check the internet and press Send again";
            });
        }

        static string Header()
        {
            var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(FlexReport).Assembly);
            return $"From **{AnonId()}** · Unity {Application.unityVersion} · {SystemInfo.operatingSystem} · " +
                   $"FlexLab {pkg?.version ?? "?"} · {(EditorApplication.isPlaying ? "in Play" : "Edit mode")}{(LiveSession.Active ? " · in a room" : "")}";
        }

        // FlexLab's own token that can only open issues in the FlexLab repository: reports go out from anyone, no GitHub login
        // needed (stored turned around, not as plain text). Empty — the person's GitHub CLI login is used.
        const string Shared = "V1JWQTgwblZVWUtPTlFZRzhaS3IxcmphbXhnc2JBM1dtaGVlRHo5WkI2akRRY0o3WGtDSEZtTWN3Q0pfbzNZUkdZb3o3djM3MElTUDJXN0ExMV90YXBfYnVodGln";
        static string Token { get { try { var k = Encoding.UTF8.GetString(Convert.FromBase64String(Shared)).ToCharArray(); Array.Reverse(k); return new string(k); } catch { return ""; } } }
        static System.Net.Http.HttpClient http;

        /// GitHub's REST API with FlexLab's token: (HTTP code, answer).
        static (int, string) Api(string path, string json)
        {
            http ??= new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, "https://api.github.com" + path) { Content = new System.Net.Http.StringContent(json, Encoding.UTF8, "application/json") };
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
            req.Headers.UserAgent.ParseAdd("FlexLab"); req.Headers.Accept.ParseAdd("application/vnd.github+json");
            try { using var res = http.SendAsync(req).GetAwaiter().GetResult(); return ((int)res.StatusCode, res.Content.ReadAsStringAsync().GetAwaiter().GetResult()); }
            catch (Exception e) { return (-1, e.Message); }
        }
        static string J(string s) => Newtonsoft.Json.JsonConvert.ToString(s ?? "");

        /// A new issue (title, body) → its number, or an error text. FlexLab's token first, else the person's GitHub CLI.
        static (int num, string err) NewIssue(string gh, string cwd, string repo, string title, string body)
        {
            if (Token.Length > 0)
            {
                var (code, outp) = Api($"/repos/{repo}/issues", "{\"title\":" + J(title) + ",\"body\":" + J(body) + "}");
                if (code == 201) { int.TryParse(System.Text.RegularExpressions.Regex.Match(outp, @"""number""\s*:\s*(\d+)").Groups[1].Value, out var n); return (n, null); }
                if (gh == null) return (0, $"GitHub said {code}");
            }
            if (gh == null) return (0, "no way to send");
            var (c2, o2) = Run(gh, cwd, $"issue create --repo {repo} --title \"{title}\" --body-file -", body);
            if (c2 != 0) return (0, Short(o2.Trim(), 160));
            int.TryParse(System.Text.RegularExpressions.Regex.Match(o2, @"/issues/(\d+)").Groups[1].Value, out var n2); return (n2, null);
        }

        static string Comment(string gh, string cwd, string repo, int issue, string body)
        {
            if (Token.Length > 0)
            {
                var (code, outp) = Api($"/repos/{repo}/issues/{issue}/comments", "{\"body\":" + J(body) + "}");
                if (code == 201) return null;
                if (gh == null) return $"GitHub said {code}";
            }
            if (gh == null) return "no way to send";
            var (c2, o2) = Run(gh, cwd, $"issue comment {issue} --repo {repo} --body-file -", body);
            return c2 == 0 ? null : Short(o2.Trim(), 160);
        }

        internal static string Gh()
        {
            bool win = Application.platform == RuntimePlatform.WindowsEditor;
            var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Concat(win ? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI") } : new[] { "/opt/homebrew/bin", "/usr/local/bin" });
            foreach (var d in dirs) { if (string.IsNullOrEmpty(d)) continue; string p; try { p = Path.Combine(d.Trim('"'), win ? "gh.exe" : "gh"); } catch { continue; } if (File.Exists(p)) return p; }   // Windows PATH entries may be quoted or odd
            return null;
        }

        internal static (int, string) Run(string exe, string cwd, string args, string stdin)
        {
            var psi = new ProcessStartInfo(exe, args) { WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
            psi.EnvironmentVariables["GH_PROMPT_DISABLED"] = "1";
            using var p = Process.Start(psi);
            var w = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)); w.Write(stdin); w.Close();
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(60000)) { try { p.Kill(); } catch { } return (-1, "timeout"); }
            return (p.ExitCode, o.Result + e.Result);
        }

        static void Load()
        {
            lock (gate)
            {
                if (store != null) return;
                try { store = File.Exists(FilePath) ? JsonUtility.FromJson<Store>(File.ReadAllText(FilePath)) ?? new Store() : new Store(); } catch { store = new Store(); }
                store.pending.RemoveAll(x => x.kind != "FlexLab AI" && !Ours(x.text, x.stack));   // collected by an older version
            }
        }
        static void Save() { lock (gate) try { Directory.CreateDirectory(Dir); File.WriteAllText(FilePath, JsonUtility.ToJson(store)); } catch { } }
        static string Short(string s, int n) => string.IsNullOrEmpty(s) ? "" : s.Length > n ? s.Substring(0, n) + "…" : s;
        static string FirstLines(string s, int n) => string.Join("\n", (s ?? "").Split('\n').Where(l => l.Trim().Length > 0).Take(n));
        static string Clean(string s) => (s ?? "").Replace("\"", "'").Replace("\n", " ");
    }

    /// A small window: write what went wrong (or an idea) — it goes to the FlexLab team as a GitHub issue.
    public class FeedbackWindow : EditorWindow
    {
        string text = ""; bool withErrors = true; string result = ""; Task<string> sending;
        public static void Open()
        {
            var w = GetWindow<FeedbackWindow>(true, "Feedback to the FlexLab team", true);
            w.minSize = w.maxSize = new Vector2(420, 300); w.result = "";
        }
        void Update() { Blink(this); if (sending != null && sending.IsCompleted) { result = sending.IsFaulted ? "not sent: " + sending.Exception?.InnerException?.Message : sending.Result; sending = null; if (result.StartsWith("sent")) text = ""; Repaint(); } }
        void OnGUI()
        {
            Init();
            var W = position.width; var H = position.height;
            Box(new Rect(0, 0, W, H), bg, 0);
            GUI.Label(new Rect(16, 12, W - 32, 22), "What went wrong? (or an idea)", new GUIStyle(sTitle) { fontSize = 13 });
            var box = new Rect(16, 40, W - 32, H - 130);
            Box(box, field, 10); Frame(box, line, 10);
            text = EditorGUI.TextArea(new Rect(box.x + 10, box.y + 8, box.width - 20, box.height - 16), text, sInput);
            if (text.Length == 0) GUI.Label(new Rect(box.x + 10, box.y + 8, box.width - 20, 20), "e.g. FlexLab AI broke the door, here's what I did…", sHint);
            int n = FlexReport.PendingCount;
            withErrors = Switch(new Rect(12, H - 84, W - 24, 30), $"Attach recent errors ({n})", withErrors);
            var send = new Rect(W - 16 - 120, H - 46, 120, 32);
            if (Pill(send, sending != null ? "Sending…" : "Send", true) && sending == null && text.Trim().Length > 0)
                sending = FlexReport.SendFeedback(text, withErrors);
            if (result.Length > 0) GUI.Label(new Rect(16, H - 46, W - 160, 32), Fit(result, sSideSub, W - 160), new GUIStyle(sSideSub) { alignment = TextAnchor.MiddleLeft, normal = { textColor = result.StartsWith("sent") ? new Color(0.42f, 0.76f, 0.48f) : muted } });
        }
    }
}
