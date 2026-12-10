using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using FlexLab.Live.Hot;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// Check for everyone in the room: the same C# lines as run.cs run in the game for each person (host and guests), answers are
    /// collected by name, e.g. "did the door open for the guest too?". CLI: unity command flexlab run --everywhere; by file:
    /// Library/FlexLabLive/run-all.cs → run-all-result.txt.
    [InitializeOnLoad]
    public static class RemoteRun
    {
        public const string File_ = "Library/FlexLabLive/run-all.cs", Result = "Library/FlexLabLive/run-all-result.txt";
        static readonly Dictionary<string, (Dictionary<string, string> got, HashSet<string> waitFor, TaskCompletionSource<string> tcs, double until)> asks = new();
        static readonly ConcurrentQueue<Action> main = new();
        static readonly Dictionary<string, int> expect = new();
        static readonly HashSet<string> seen = new();

        static RemoteRun() { EditorApplication.update += Tick; }

        /// Run here and for everyone in the room; result grouped by name. Waits no longer than timeout seconds.
        public static Task<string> Everywhere(string code, double timeout = 60)
        {
            var id = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<string>();
            var others = LiveSession.Active ? LiveSession.Peers().Count : 0;
            asks[id] = (new Dictionary<string, string>(), new HashSet<string>(), tcs, EditorApplication.timeSinceStartup + timeout);
            expect[id] = others;
            if (LiveSession.Active && others > 0) LiveSession.Net.Send(new JObject { ["op"] = "run.req", ["id"] = id, ["code"] = code, ["by"] = LiveSession.Name });
            var mine = HotReload.RunAsync(code);
            mine.ContinueWith(t => main.Enqueue(() => Got(id, LiveSession.Name + " (you)", t.Result)));
            return tcs.Task;
        }

        static void Got(string id, string who, string text)
        {
            if (!asks.TryGetValue(id, out var a)) return;
            a.got[who] = text;
            if (a.got.Count >= expect[id] + 1 && a.got.Keys.Any(k => k.EndsWith("(you)"))) Finish(id);
        }

        static void Finish(string id)
        {
            var a = asks[id]; asks.Remove(id);
            var sb = new StringBuilder();
            foreach (var kv in a.got) sb.Append("== ").Append(kv.Key).Append('\n').Append(kv.Value.TrimEnd()).Append("\n\n");
            int missing = expect[id] + 1 - a.got.Count; expect.Remove(id);
            if (missing > 0) sb.Append("== ").Append(missing).Append(" more did not answer (Unity busy, left the room or no connection)\n");
            a.tcs.TrySetResult(sb.ToString());
        }

        internal static void OnMessage(JObject m)
        {
            if ((string)m["op"] == "run.req")
            {
                var id = (string)m["id"];
                if (!seen.Add(id)) return;   // already ran this request
                LiveSession.Note($"check from {(string)m["by"]}: running it here");
                HotReload.RunAsync((string)m["code"]).ContinueWith(t => main.Enqueue(() =>
                    LiveSession.Net?.Send(new JObject { ["op"] = "run.res", ["id"] = id, ["who"] = LiveSession.Name, ["text"] = t.Result })));
            }
            else if ((string)m["op"] == "run.res") Got((string)m["id"], (string)m["who"], (string)m["text"]);
        }

        static Task<string> fileRun;
        static void Tick()
        {
            while (main.TryDequeue(out var a)) { try { a(); } catch (Exception e) { FlexLog.LogException(e); } }
            foreach (var id in asks.Where(kv => EditorApplication.timeSinceStartup > kv.Value.until).Select(kv => kv.Key).ToList()) Finish(id);
            // File channel for agents without the Unity CLI.
            if (fileRun == null && File.Exists(File_))
            {
                string code; try { code = File.ReadAllText(File_); File.Delete(File_); } catch { return; }
                fileRun = Everywhere(code);
            }
            if (fileRun != null && fileRun.IsCompleted) { try { File.WriteAllText(Result, fileRun.Result); } catch { } fileRun = null; }
        }
    }

    /// Different code versions between members: after each applied edit a member sends hashes of its .cs files, the others
    /// compare them with their own. A mismatch shows in the FlexLab window and in hot-status (VERSION lines), so the agent
    /// doesn't have to guess why an RPC "didn't arrive".
    [InitializeOnLoad]
    public static class CodeVersions
    {
        public static readonly Dictionary<string, Dictionary<string, string>> Others = new();   // name → path → their hash
        public static IEnumerable<(string who, string path)> Mismatches()
        {
            foreach (var kv in Others)
                foreach (var f in kv.Value)
                    if (File.Exists(f.Key) && Hash(f.Key) != f.Value) yield return (kv.Key, f.Key);
        }

        static CodeVersions()
        {
            HotReload.FilesChecked += (ok, failed) => Announce(ok);
            HotReload.ExtraStatus.Add(() => Mismatches().Take(10).Select(m => $"VERSION: {m.who} has a different {m.path} (not arrived yet, or they have their own edit). Network calls between you may not match"));
        }

        static void Announce(string[] files)
        {
            if (!LiveSession.Active || files == null || files.Length == 0) return;
            var j = new JObject();
            foreach (var f in files) if (File.Exists(f)) j[f] = Hash(f);
            LiveSession.Net.Send(new JObject { ["op"] = "code.ver", ["who"] = LiveSession.Name, ["files"] = j });
        }

        internal static void OnMessage(JObject m)
        {
            var who = (string)m["who"];
            if (!Others.TryGetValue(who, out var d)) Others[who] = d = new Dictionary<string, string>();
            foreach (var p in (JObject)m["files"]) d[p.Key] = (string)p.Value;
            var bad = ((JObject)m["files"]).Properties().Where(p => File.Exists(p.Name) && Hash(p.Name) != (string)p.Value).Select(p => p.Name).ToList();
            if (bad.Count > 0) LiveSession.Note($"⚠ {who} has a different version: {string.Join(", ", bad.Select(Path.GetFileName))}");
        }

        static string Hash(string path) { using var sha = SHA256.Create(); return Convert.ToBase64String(sha.ComputeHash(File.ReadAllBytes(path))).Substring(0, 16); }
    }
}
