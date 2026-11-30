using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// The room of this branch, found without sending codes around: the host writes its current room code into an issue of the game's
    /// private GitHub repository ("FlexLab room: <branch>", through the person's gh login); teammates' FlexLab reads it to join, and
    /// follows it when the host changes ("Become the host" after the host is gone). The room key never goes there.
    [InitializeOnLoad]
    public static class RoomLink
    {
        public static string Status { get; private set; } = "";
        /// What the issue says now (null — not read yet / none): code, who hosts, when.
        public static (string code, string host, DateTime at)? Current { get; private set; }
        public static event Action Changed;
        static Task<(string, string, DateTime)?> reading; static Task<string> writing;
        static double nextRead, lostSince; static string published;

        static RoomLink() { EditorApplication.update += Tick; }

        /// "owner/repo" of the game's GitHub origin, or null.
        static string Repo()
        {
            var url = Autosave.Git(Path.GetFullPath("."), null, "remote get-url origin").outp.Trim();
            var m = Regex.Match(url, @"github\.com[/:]([^/]+)/([^/\s]+?)(\.git)?$");
            return m.Success ? m.Groups[1].Value + "/" + m.Groups[2].Value : null;
        }
        static string Branch => LiveSession.Git.branch ?? "";
        static string Title(string branch) => "FlexLab room: " + branch;

        /// Read the room of this branch now (background).
        /// Tests: a local file instead of the GitHub issue (FLEXLAB_ROOMLINK_FILE).
        static string TestFile => Environment.GetEnvironmentVariable("FLEXLAB_ROOMLINK_FILE");

        public static void Refresh()
        {
            if (reading != null) return;
            if (TestFile is string tf && tf.Length > 0)
            {
                reading = Task.Run(() =>
                {
                    if (!File.Exists(tf)) return ((string, string, DateTime)?)null;
                    var j = JObject.Parse(File.ReadAllText(tf));
                    return (string)j["code"] is string c && c.Length > 0 ? (c, (string)j["host"], DateTime.UtcNow) : ((string, string, DateTime)?)null;
                });
                return;
            }
            var repo = Repo(); var gh = FlexReport.Gh(); var cwd = Path.GetFullPath("."); var title = Title(Branch);
            if (repo == null || gh == null) { Status = repo == null ? "the game isn't on GitHub — share the room code yourself" : "needs GitHub CLI (gh) signed in"; Changed?.Invoke(); return; }
            reading = Task.Run(() =>
            {
                var (code, outp) = FlexReport.Run(gh, cwd, $"issue list --repo {repo} --state open --search \"\\\"{title}\\\" in:title\" --json number,title,body --limit 5", "");
                if (code != 0) return null;
                foreach (var i in JArray.Parse(outp.Substring(Math.Max(0, outp.IndexOf('[')))))
                {
                    if ((string)i["title"] != title) continue;
                    var mm = Regex.Match((string)i["body"] ?? "", @"<!-- flexlab-room (\{.*?\}) -->");
                    if (!mm.Success) continue;
                    var j = JObject.Parse(mm.Groups[1].Value);
                    if ((string)j["code"] is not string c || c.Length == 0) return ((string, string, DateTime)?)null;
                    return (c, (string)j["host"], (DateTime?)j["at"] ?? DateTime.MinValue);
                }
                return ((string, string, DateTime)?)null;
            });
        }

        /// Host: write my room code (or "closed") into the issue.
        static void Publish(string code)
        {
            if (writing != null) return;
            if (TestFile is string tf && tf.Length > 0)
            {
                File.WriteAllText(tf, new JObject { ["code"] = code ?? "", ["host"] = LiveSession.Name }.ToString());
                Status = code != null ? "room link shared" : ""; Changed?.Invoke(); return;
            }
            var repo = Repo(); var gh = FlexReport.Gh(); var cwd = Path.GetFullPath("."); var branch = Branch; var title = Title(branch); var who = LiveSession.Name;
            if (repo == null || gh == null) return;
            var body = $"The FlexLab room of branch `{branch}`. FlexLab reads and writes this — don't edit. Join from FlexLab → Team → Join the room of this branch.\n\n" +
                       $"<!-- flexlab-room {new JObject { ["code"] = code ?? "", ["host"] = who, ["at"] = DateTime.UtcNow }.ToString(Newtonsoft.Json.Formatting.None)} -->";
            writing = Task.Run(() =>
            {
                var (c, outp) = FlexReport.Run(gh, cwd, $"issue list --repo {repo} --state open --search \"\\\"{title}\\\" in:title\" --json number,title --limit 5", "");
                int num = 0;
                if (c == 0) foreach (var i in JArray.Parse(outp.Substring(Math.Max(0, outp.IndexOf('['))))) if ((string)i["title"] == title) { num = (int)i["number"]; break; }
                var r = num > 0 ? FlexReport.Run(gh, cwd, $"issue edit {num} --repo {repo} --body-file -", body) : (1, "");
                // can't edit someone else's issue with read access → a new one; readers take the newest
                if (r.Item1 != 0) r = FlexReport.Run(gh, cwd, $"issue create --repo {repo} --title \"{title}\" --body-file -", body);
                return r.Item1 == 0 ? (code != null ? "room link shared on GitHub — teammates join with one click" : "") : "couldn't share the room link: " + r.Item2.Trim().Split('\n').Last();
            });
        }

        /// Join the room of this branch (reads the code, then connects).
        public static void Join(string key)
        {
            joinKey = key; wantJoin = true; Refresh();
            Status = "looking for the room of this branch…"; Changed?.Invoke();
        }
        static bool wantJoin; static string joinKey;

        /// The host is gone: open the room here (with a tunnel) — the link updates and the others follow.
        public static void BecomeHost(string key, int port)
        {
            LiveSession.Start(true, null, port, key);
            if (FlexTunnel.Exe() != null) FlexTunnel.Start(port);
            Status = "you're the host now — the others follow the link"; Changed?.Invoke();
        }

        /// The host has been away this long (seconds), 0 = connected or not in a room.
        public static double HostGoneFor => lostSince > 0 ? EditorApplication.timeSinceStartup - lostSince : 0;

        static void Tick()
        {
            var now = EditorApplication.timeSinceStartup;
            if (writing != null && writing.IsCompleted) { Status = writing.IsFaulted ? "" : writing.Result; writing = null; Changed?.Invoke(); }
            if (reading != null && reading.IsCompleted)
            {
                Current = reading.IsFaulted ? null : reading.Result; reading = null; Changed?.Invoke();
                if (wantJoin)
                {
                    wantJoin = false;
                    if (Current is { } c) { following = c.code; LiveSession.Start(false, c.code, 0, joinKey); Status = $"joining {c.host}'s room…"; }
                    else Status = "nobody has opened the room of this branch yet — open it yourself (you'll be the host)";
                    Changed?.Invoke();
                }
                // a member who lost the host: the link moved → follow it
                var net = LiveSession.Net;
                if (net != null && !net.IsHost && !net.Connected && Current is { } cur && cur.code != following)
                { following = cur.code; LiveSession.Start(false, cur.code, 0, EditorPrefs.GetString("FlexLab.Live.Key", "")); Status = $"{cur.host} is the host now — joining"; Changed?.Invoke(); }
                // a host whose place was taken while it was away: become a member of the new room
                if (net != null && net.IsHost && Current is { } cur2 && published != null && cur2.code != published && cur2.code.Length > 0)
                { published = null; FlexTunnel.Stop(); LiveSession.Start(false, cur2.code, 0, EditorPrefs.GetString("FlexLab.Live.Key", "")); Status = $"{cur2.host} took over the room while you were away — you joined it"; Changed?.Invoke(); }
            }
            if (now < nextRead) return;
            nextRead = now + 5;
            var n = LiveSession.Net;
            // host: share the code once the tunnel has one; say "closed" when the room closes
            if (n != null && n.IsHost && FlexTunnel.Code.Length > 0 && FlexTunnel.Code != published) { published = FlexTunnel.Code; Publish(published); }
            if ((n == null || !n.IsHost) && published != null) { published = null; if (n == null) Publish(null); }   // the room closed: say so
            // member: track how long the host is gone; look at the link every 20 s meanwhile
            if (n != null && !n.IsHost) { if (n.Connected) lostSince = 0; else if (lostSince == 0) lostSince = now; }
            else lostSince = 0;
            if (n != null && !n.IsHost && !n.Connected && now - lastPoll > 20) { lastPoll = now; Refresh(); }
            if (n != null && n.IsHost && published != null && now - lastPoll > 60) { lastPoll = now; Refresh(); }   // someone took over while I was away?
        }
        static double lastPoll; static string following;
    }
}
